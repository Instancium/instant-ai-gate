namespace InstantAIGate.Core.Services.Inference;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Dtos.Status;
using InstantAIGate.Core.Exceptions;
using InstantAIGate.Core.Interfaces.Inference;
using InstantAIGate.Core.Interfaces.Native;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

public sealed class SessionInferenceManager : ISessionInferenceManager, IDisposable
{
    private sealed class StatefulSessionEntry : IDisposable
    {
        public SessionStartRequest Request { get; }
        public string RepoId => Request.RepoId;
        public DateTimeOffset CreatedAt { get; }
        public int PastTokens { get; set; } = 0;
        public List<int> TokenSequence { get; } = new();
        public readonly SemaphoreSlim ExecutionGate = new(1, 1);
        public readonly SemaphoreSlim ContextInitGate = new(1, 1);
        public readonly object LockObj = new();
        public InferenceContext? ActiveContext { get; set; }
        public DateTimeOffset LastAccessed { get; private set; }
        public string? BoundConnectionId { get; set; }
        public CancellationTokenSource? DisconnectGraceCts { get; set; }
        public TurnCancellationScope? ActiveTurnScope { get; set; }
        public double LastPromptTps { get; set; }
        public double LastEvalTps { get; set; }

        public StatefulSessionEntry(SessionStartRequest request, DateTimeOffset createdAt, string? connectionId = null)
        {
            Request = request;
            CreatedAt = createdAt;
            LastAccessed = createdAt;
            BoundConnectionId = connectionId;
        }

        public void Touch(DateTimeOffset now) => LastAccessed = now;

        public void CancelDisconnectGrace()
        {
            if (DisconnectGraceCts != null)
            {
                try
                {
                    DisconnectGraceCts.Cancel();
                    DisconnectGraceCts.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
                DisconnectGraceCts = null;
            }
        }

        public TurnCancellationScope? DetachActiveTurnScope()
        {
            lock (LockObj)
            {
                TurnCancellationScope? activeTurn = ActiveTurnScope;
                ActiveTurnScope = null;
                return activeTurn;
            }
        }

        public void Dispose()
        {
            TurnCancellationScope? activeTurn = DetachActiveTurnScope();
            activeTurn?.RequestTurnCancellation();
            CancelDisconnectGrace();
            ActiveContext?.Dispose();
            ExecutionGate.Dispose();
            ContextInitGate.Dispose();
        }
    }

    private readonly IModelManager _modelManager;
    private readonly IBackendFacade _backendFacade;
    private readonly ILogger<SessionInferenceManager> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _idleTimeout;
    private readonly TimeSpan _disconnectGracePeriod;
    private readonly ConcurrentDictionary<string, StatefulSessionEntry> _sessions = new();
    private readonly ITimer _cleanupTimer;
    private bool _disposed;

    public SessionInferenceManager(
        IModelManager modelManager,
        IBackendFacade backendFacade,
        ILogger<SessionInferenceManager> logger,
        TimeProvider? timeProvider = null,
        TimeSpan? idleTimeout = null,
        IOptions<SessionSettings>? sessionOptions = null,
        TimeSpan? disconnectGracePeriod = null)
    {
        _modelManager = modelManager ?? throw new ArgumentNullException(nameof(modelManager));
        _backendFacade = backendFacade ?? throw new ArgumentNullException(nameof(backendFacade));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;

        var options = sessionOptions?.Value ?? new SessionSettings();
        _idleTimeout = idleTimeout ?? options.IdleTimeout;
        _disconnectGracePeriod = disconnectGracePeriod ?? options.DisconnectGracePeriod;

        _cleanupTimer = _timeProvider.CreateTimer(
            _ => _ = CleanupIdleSessionsAsync(),
            null,
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(1));
    }

    public Task CreateSessionAsync(SessionStartRequest request, CancellationToken ct = default)
    {
        return CreateSessionAsync(request, connectionId: null, ct);
    }

    /// <summary>
    /// Creates or resumes a session with optional connection binding. Idempotent:
    /// if the session already exists (e.g. client reconnected after a network blink),
    /// it cancels any pending disconnect grace timer, rebinds the connectionId,
    /// touches the entry, and preserves the KV-cache.
    /// </summary>
    public Task CreateSessionAsync(SessionStartRequest request, string? connectionId, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_sessions.TryGetValue(request.SessionId, out var existingSession))
        {
            lock (existingSession.LockObj)
            {
                existingSession.CancelDisconnectGrace();
                existingSession.BoundConnectionId = connectionId;
                existingSession.Touch(_timeProvider.GetUtcNow());
            }
            _logger.LogInformation(
                "Resumed existing session {SessionId} after reconnect (BoundConnectionId: {ConnectionId}). KV-cache preserved.",
                request.SessionId, connectionId ?? "none");
            return Task.CompletedTask;
        }

        var entry = new StatefulSessionEntry(request, _timeProvider.GetUtcNow(), connectionId);
        if (!_sessions.TryAdd(request.SessionId, entry))
        {
            if (_sessions.TryGetValue(request.SessionId, out var racedSession))
            {
                lock (racedSession.LockObj)
                {
                    racedSession.CancelDisconnectGrace();
                    racedSession.BoundConnectionId = connectionId;
                    racedSession.Touch(_timeProvider.GetUtcNow());
                }
                _logger.LogInformation(
                    "Resumed existing session {SessionId} after reconnect (race resolved, BoundConnectionId: {ConnectionId}). KV-cache preserved.",
                    request.SessionId, connectionId ?? "none");
            }
            return Task.CompletedTask;
        }

        _logger.LogInformation(
            "Created new session {SessionId} for model {RepoId} (BoundConnectionId: {ConnectionId})",
            request.SessionId, request.RepoId, connectionId ?? "none");
        return Task.CompletedTask;
    }

    public void BindConnection(string sessionId, string connectionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        if (_sessions.TryGetValue(sessionId, out var session))
        {
            lock (session.LockObj)
            {
                session.CancelDisconnectGrace();
                session.BoundConnectionId = connectionId;
                session.Touch(_timeProvider.GetUtcNow());
            }
        }
    }

    public void UnbindConnection(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        if (_sessions.TryGetValue(sessionId, out var session))
        {
            lock (session.LockObj)
            {
                session.BoundConnectionId = null;
            }
        }
    }

    /// <summary>
    /// Called when a transport connection drops. Identifies all sessions bound
    /// to this connectionId and arms a Grace Period timer. If the client does not
    /// reconnect within the grace period, the session slot is automatically evicted.
    /// </summary>
    public void NotifyConnectionDisconnected(string connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId)) return;

        foreach (var kvp in _sessions)
        {
            var session = kvp.Value;
            var sessionId = kvp.Key;
            lock (session.LockObj)
            {
                bool isBound = string.Equals(session.BoundConnectionId, connectionId, StringComparison.OrdinalIgnoreCase);
                if (isBound)
                {
                    session.CancelDisconnectGrace();
                    var cts = new CancellationTokenSource();
                    session.DisconnectGraceCts = cts;
                    session.BoundConnectionId = null;
                    _logger.LogInformation(
                        "Connection {ConnectionId} dropped for session {SessionId}. Grace period of {GracePeriod}s started.",
                        connectionId, sessionId, _disconnectGracePeriod.TotalSeconds);
                    _ = ScheduleGracePeriodEvictionAsync(sessionId, cts);
                }
            }
        }
    }

    private async Task ScheduleGracePeriodEvictionAsync(string sessionId, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(_disconnectGracePeriod, _timeProvider, cts.Token);
            _logger.LogInformation(
                "Grace period expired for disconnected session {SessionId}. Evicting context from VRAM.",
                sessionId);
            await ReleaseSessionAsync(sessionId, destroySlot: false, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug(
                "Grace period cancelled for session {SessionId}. Client reconnected successfully.",
                sessionId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Error during grace period eviction for session {SessionId}",
                sessionId);
        }
        finally
        {
            cts.Dispose();
        }
    }

    /// <summary>
    /// Releases a session. Signals any active generation turn to cancel BEFORE awaiting
    /// <c>ExecutionGate</c> so release/force-kill never deadlocks against an in-flight turn,
    /// while still waiting for native <c>llama_decode</c> to exit to prevent 0xc0000005 crashes.
    /// </summary>
    public async Task ReleaseSessionAsync(string sessionId, bool destroySlot = false, CancellationToken ct = default)
    {
        await ReleaseSessionInternalAsync(sessionId, destroySlot);
    }

    private async Task<bool> ReleaseSessionInternalAsync(string sessionId, bool destroySlot)
    {
        if (!_sessions.TryRemove(sessionId, out var session))
        {
            return false;
        }

        // WHY SIGNAL BEFORE WAITING: once removed from _sessions, external CancelGeneration can no
        // longer locate the entry. Canceling the active turn first ensures LlamaInference exits
        // its decode loop and releases ExecutionGate promptly instead of deadlocking.
        TurnCancellationScope? activeTurn;
        lock (session.LockObj)
        {
            session.CancelDisconnectGrace();
            activeTurn = session.ActiveTurnScope;
            session.ActiveTurnScope = null;
        }
        activeTurn?.RequestTurnCancellation();

        bool gateAcquired = false;
        bool sessionDisposed = false;
        try
        {
            await session.ExecutionGate.WaitAsync(CancellationToken.None);
            gateAcquired = true;

            if (destroySlot && session.ActiveContext != null)
            {
                session.ActiveContext.SuppressPool = true;
                _logger.LogInformation(
                    "Force-destroying session {SessionId} with VRAM slot release",
                    sessionId);
            }
            else
            {
                _logger.LogInformation(
                    "Releasing session {SessionId}, returning context to pool",
                    sessionId);
            }

            session.Dispose();
            sessionDisposed = true;
            return true;
        }
        catch (ObjectDisposedException)
        {
            _logger.LogDebug(
                "ExecutionGate already disposed during release of session {SessionId}",
                sessionId);
            return false;
        }
        finally
        {
            if (gateAcquired && !sessionDisposed)
            {
                try
                {
                    session.ExecutionGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
                catch (SemaphoreFullException)
                {
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task<int> EvictInactiveSessionsForModelAsync(
        string repoId,
        bool destroySlot = true,
        CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(repoId))
        {
            return 0;
        }

        var candidates = new List<string>();
        foreach (var kvp in _sessions)
        {
            var session = kvp.Value;
            if (!string.Equals(session.RepoId, repoId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                lock (session.LockObj)
                {
                    bool isGenerating = session.ExecutionGate.CurrentCount == 0 || session.ActiveTurnScope != null;
                    if (!isGenerating)
                    {
                        candidates.Add(kvp.Key);
                    }
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        int evicted = 0;
        foreach (string sessionId in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (await ReleaseSessionInternalAsync(sessionId, destroySlot))
            {
                evicted++;
            }
        }

        if (evicted > 0)
        {
            _logger.LogInformation(
                "Evicted {Count} inactive session(s) for model '{RepoId}' (DestroySlot={DestroySlot}).",
                evicted, repoId, destroySlot);
        }

        return evicted;
    }

    public bool TryGetSessionRepoId(string sessionId, out string? repoId)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            repoId = session.RepoId;
            return true;
        }
        repoId = null;
        return false;
    }

    public async Task<IDisposable> AcquireSessionExecutionGateAsync(string sessionId, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Session '{sessionId}' is not active.");
        }

        session.Touch(_timeProvider.GetUtcNow());
        await session.ExecutionGate.WaitAsync(ct);
        return new Releaser(session.ExecutionGate);
    }

    /// <inheritdoc />
    public TurnCancellationScope BeginTurnCancellation(string sessionId, CancellationToken externalToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Session '{sessionId}' is not active.");
        }

        TurnCancellationScope? scope = null;
        scope = new TurnCancellationScope(
            externalToken,
            onDispose: () =>
            {
                lock (session.LockObj)
                {
                    if (ReferenceEquals(session.ActiveTurnScope, scope))
                    {
                        session.ActiveTurnScope = null;
                    }
                }
            });

        TurnCancellationScope? previousScope;
        lock (session.LockObj)
        {
            previousScope = session.ActiveTurnScope;
            session.ActiveTurnScope = scope;
            session.Touch(_timeProvider.GetUtcNow());
        }

        previousScope?.RequestTurnCancellation();
        return scope;
    }

    /// <inheritdoc />
    public bool CancelActiveGeneration(string sessionId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return false;
        }

        TurnCancellationScope? activeScope;
        lock (session.LockObj)
        {
            activeScope = session.ActiveTurnScope;
        }

        if (activeScope is null)
        {
            return false;
        }

        bool cancelled = activeScope.RequestTurnCancellation();
        if (cancelled)
        {
            _logger.LogInformation("Graceful generation cancellation signaled for session {SessionId}.", sessionId);
        }
        return cancelled;
    }

    public async Task<InferenceContext> GetOrCreateContextAsync(string sessionId, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Session '{sessionId}' is not active.");
        }

        session.Touch(_timeProvider.GetUtcNow());
        if (session.ActiveContext != null)
        {
            return session.ActiveContext;
        }

        await session.ContextInitGate.WaitAsync(ct);
        try
        {
            if (session.ActiveContext != null)
            {
                return session.ActiveContext;
            }

            await ReclaimSlotIfModelAtCapacityAsync(sessionId, session.RepoId, ct);

            try
            {
                session.ActiveContext = await _modelManager.AcquireContextAsync(session.RepoId, ct);
                return session.ActiveContext;
            }
            catch (GatewayOperationException ex) when (ex.ErrorCode == GatewayErrorCode.InsufficientVram)
            {
                int reclaimed = await ReclaimDisconnectedSessionsForVramAsync(sessionId, ct);
                if (reclaimed <= 0)
                {
                    throw;
                }

                _logger.LogWarning(
                    "Context allocation for session {SessionId} on '{RepoId}' hit VRAM pressure; " +
                    "reclaimed {ReclaimedCount} disconnected grace-period session(s) and retrying once.",
                    sessionId, session.RepoId, reclaimed);

                session.ActiveContext = await _modelManager.AcquireContextAsync(session.RepoId, ct);
                return session.ActiveContext;
            }
        }
        finally
        {
            session.ContextInitGate.Release();
        }
    }

    /// <summary>
    /// Proactively evicts the least-recently-used non-generating session (preferring disconnected
    /// grace-period sessions over connected idle ones) when the target model has already reached
    /// its configured <see cref="ModelSettings.MaxContexts"/> ceiling.
    /// WHY: prevents new interactive requests from stalling behind lingering disconnected tabs.
    /// </summary>
    private async Task ReclaimSlotIfModelAtCapacityAsync(string requestingSessionId, string repoId, CancellationToken ct)
    {
        ModelSettings? settings = _modelManager.GetModelSettings(repoId);
        int maxContexts = settings is { MaxContexts: > 0 } ? settings.MaxContexts : 4;

        int allocatedCount = 0;
        var candidates = new List<(string SessionId, bool IsDisconnected, DateTimeOffset LastAccessed)>();

        foreach (var kvp in _sessions)
        {
            var entry = kvp.Value;
            if (!string.Equals(entry.RepoId, repoId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                lock (entry.LockObj)
                {
                    if (entry.ActiveContext == null)
                    {
                        continue;
                    }

                    allocatedCount++;

                    if (string.Equals(kvp.Key, requestingSessionId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    bool isGenerating = entry.ExecutionGate.CurrentCount == 0 || entry.ActiveTurnScope != null;
                    if (!isGenerating)
                    {
                        candidates.Add((kvp.Key, entry.DisconnectGraceCts != null, entry.LastAccessed));
                    }
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (allocatedCount < maxContexts || candidates.Count == 0)
        {
            return;
        }

        // Priority: oldest disconnected grace-period session first, then oldest connected idle session.
        var victim = candidates
            .OrderByDescending(c => c.IsDisconnected)
            .ThenBy(c => c.LastAccessed)
            .First();

        ct.ThrowIfCancellationRequested();
        _logger.LogInformation(
            "Model '{RepoId}' context pool saturated ({Allocated}/{MaxContexts}); " +
            "evicting LRU inactive session {VictimSessionId} (Disconnected={IsDisconnected}) for {RequestingSessionId}.",
            repoId, allocatedCount, maxContexts, victim.SessionId, victim.IsDisconnected, requestingSessionId);

        await ReleaseSessionInternalAsync(victim.SessionId, destroySlot: false);
    }

    /// <summary>
    /// Destroys native VRAM contexts held by non-generating disconnected grace-period sessions
    /// across all loaded models when a fresh context allocation encounters VRAM exhaustion.
    /// </summary>
    private async Task<int> ReclaimDisconnectedSessionsForVramAsync(string requestingSessionId, CancellationToken ct)
    {
        var victims = new List<(string SessionId, DateTimeOffset LastAccessed)>();

        foreach (var kvp in _sessions)
        {
            if (string.Equals(kvp.Key, requestingSessionId, StringComparison.Ordinal))
            {
                continue;
            }

            var entry = kvp.Value;
            try
            {
                lock (entry.LockObj)
                {
                    bool isDisconnected = entry.DisconnectGraceCts != null;
                    bool isGenerating = entry.ExecutionGate.CurrentCount == 0 || entry.ActiveTurnScope != null;
                    if (isDisconnected && !isGenerating && entry.ActiveContext != null)
                    {
                        victims.Add((kvp.Key, entry.LastAccessed));
                    }
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        int reclaimed = 0;
        foreach (var victim in victims.OrderBy(v => v.LastAccessed))
        {
            ct.ThrowIfCancellationRequested();
            if (await ReleaseSessionInternalAsync(victim.SessionId, destroySlot: true))
            {
                reclaimed++;
            }
        }

        return reclaimed;
    }

    /// <inheritdoc />
    public async Task InvalidateContextAsync(string sessionId, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return;
        }

        // WHY ContextInitGate INSTEAD OF ExecutionGate: called by LlamaInference while the caller
        // already owns ExecutionGate during native fault recovery, preventing re-entrant deadlocks.
        await session.ContextInitGate.WaitAsync(ct);
        InferenceContext? poisoned;
        try
        {
            lock (session.LockObj)
            {
                poisoned = session.ActiveContext;
                session.ActiveContext = null;
                session.PastTokens = 0;
                session.TokenSequence.Clear();
                session.Touch(_timeProvider.GetUtcNow());
            }
        }
        finally
        {
            session.ContextInitGate.Release();
        }

        if (poisoned is not null)
        {
            _logger.LogWarning(
                "Destroying faulted native context for session {SessionId} (SuppressPool=true) to protect gateway stability.",
                sessionId);
            poisoned.SuppressPool = true;
            try
            {
                poisoned.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error while disposing faulted native context for session {SessionId}.", sessionId);
            }
        }
    }

    public async Task RollbackToPositionAsync(string sessionId, int targetTokenPosition, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Session '{sessionId}' was not found.");
        }

        using (await AcquireSessionExecutionGateAsync(sessionId, ct))
        {
            lock (session.LockObj)
            {
                if (targetTokenPosition < 0 || targetTokenPosition > session.PastTokens)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(targetTokenPosition),
                        $"Target rollback position {targetTokenPosition} is invalid for current PastTokens={session.PastTokens}.");
                }

                if (session.ActiveContext?.TextContext?.Handle is IContextHandle handle)
                {
                    _backendFacade.RemoveContextMemoryRange(handle, 0, targetTokenPosition, -1);
                }

                session.PastTokens = targetTokenPosition;
                if (session.TokenSequence.Count > targetTokenPosition)
                {
                    session.TokenSequence.RemoveRange(
                        targetTokenPosition,
                        session.TokenSequence.Count - targetTokenPosition);
                }

                session.Touch(_timeProvider.GetUtcNow());
                _logger.LogDebug("Session {SessionId} rolled back to token position {TargetPosition}", sessionId, targetTokenPosition);
            }
        }
    }

    public async Task ShiftMemoryRangeAsync(string sessionId, int startPos, int count, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Session '{sessionId}' was not found.");
        }

        using (await AcquireSessionExecutionGateAsync(sessionId, ct))
        {
            lock (session.LockObj)
            {
                if (startPos < 0 || count <= 0 || (startPos + count) > session.PastTokens)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(count),
                        $"Invalid range startPos={startPos}, count={count} for PastTokens={session.PastTokens}.");
                }

                if (session.ActiveContext?.TextContext?.Handle is IContextHandle handle)
                {
                    if (!_backendFacade.CanShiftContextMemory(handle))
                    {
                        throw new NotSupportedException(
                            $"Physical KV-cache shifting is not supported for session '{sessionId}' " +
                            "due to active FlashAttention or GPU offload configuration. " +
                            "Use RollbackToPositionAsync and re-decode the suffix instead.");
                    }

                    bool removed = _backendFacade.RemoveContextMemoryRange(handle, 0, startPos, startPos + count);
                    if (!removed)
                    {
                        throw new InvalidOperationException($"Failed to remove KV memory range [{startPos}, {startPos + count}) natively.");
                    }

                    _backendFacade.ShiftContextMemoryRange(handle, 0, startPos + count, -1, -count);
                }

                session.PastTokens -= count;
                if (session.TokenSequence.Count >= (startPos + count))
                {
                    session.TokenSequence.RemoveRange(startPos, count);
                }

                session.Touch(_timeProvider.GetUtcNow());
                _logger.LogDebug(
                    "Session {SessionId} shifted KV range: removed {Count} tokens starting at {StartPos}",
                    sessionId, count, startPos);
            }
        }
    }

    public void UpdatePastTokensCount(string sessionId, int count)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            lock (session.LockObj)
            {
                session.PastTokens = count;
                session.Touch(_timeProvider.GetUtcNow());
            }
        }
    }

    public void AppendSessionTokens(string sessionId, int[] tokens)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            lock (session.LockObj)
            {
                session.TokenSequence.AddRange(tokens);
                session.Touch(_timeProvider.GetUtcNow());
            }
        }
    }

    public int[] GetSessionPrefixTokens(string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            lock (session.LockObj)
            {
                return session.TokenSequence.ToArray();
            }
        }
        return Array.Empty<int>();
    }

    public int GetPastTokensCount(string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            lock (session.LockObj)
            {
                return session.PastTokens;
            }
        }
        return 0;
    }

    public void UpdateSessionPerformance(string sessionId, double promptTps, double evalTps)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            lock (session.LockObj)
            {
                session.LastPromptTps = promptTps;
                session.LastEvalTps = evalTps;
                session.Touch(_timeProvider.GetUtcNow());
            }
        }
    }

    public IReadOnlyList<SessionTelemetryDto> GetSessionsTelemetry()
    {
        var now = _timeProvider.GetUtcNow();
        var result = new List<SessionTelemetryDto>(_sessions.Count);

        foreach (var kvp in _sessions)
        {
            var session = kvp.Value;
            try
            {
                lock (session.LockObj)
                {
                    SessionStateType state;
                    if (session.DisconnectGraceCts != null)
                    {
                        state = SessionStateType.DisconnectedGracePeriod;
                    }
                    else if (session.ExecutionGate.CurrentCount == 0)
                    {
                        state = SessionStateType.Generating;
                    }
                    else
                    {
                        state = SessionStateType.Idle;
                    }

                    int maxContextTokens = 0;
                    var modelSettings = _modelManager.GetModelSettings(session.RepoId);
                    if (modelSettings != null)
                    {
                        maxContextTokens = modelSettings.ContextSize;
                    }

                    double idleSeconds = (now - session.LastAccessed).TotalSeconds;
                    result.Add(new SessionTelemetryDto
                    {
                        SessionId = kvp.Key,
                        RepoId = session.RepoId,
                        State = state,
                        PastTokens = session.PastTokens,
                        MaxContextTokens = maxContextTokens,
                        PromptTps = session.LastPromptTps,
                        EvalTps = session.LastEvalTps,
                        CreatedAt = session.CreatedAt,
                        LastAccessedAt = session.LastAccessed,
                        IdleSeconds = Math.Max(0.0, idleSeconds),
                        HasAllocatedContext = session.ActiveContext != null,
                        BoundConnectionId = session.BoundConnectionId
                    });
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        return result;
    }

    public async Task CleanupIdleSessionsAsync()
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var kvp in _sessions)
        {
            var session = kvp.Value;
            bool shouldEvict;
            try
            {
                lock (session.LockObj)
                {
                    if (session.ExecutionGate.CurrentCount == 0 || session.ActiveTurnScope != null)
                    {
                        continue;
                    }
                    shouldEvict = now - session.LastAccessed > _idleTimeout;
                }
            }
            catch (ObjectDisposedException)
            {
                continue;
            }

            if (shouldEvict)
            {
                _logger.LogInformation("Evicting expired idle session {SessionId}", kvp.Key);
                await ReleaseSessionAsync(kvp.Key, destroySlot: false);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cleanupTimer.Dispose();
        foreach (var session in _sessions.Values)
        {
            session.Dispose();
        }
        _sessions.Clear();
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _gate;
        private bool _disposed;

        public Releaser(SemaphoreSlim gate) => _gate = gate;

        public void Dispose()
        {
            if (!_disposed)
            {
                _gate.Release();
                _disposed = true;
            }
        }
    }
}