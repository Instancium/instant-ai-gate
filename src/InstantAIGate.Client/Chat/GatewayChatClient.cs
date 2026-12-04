namespace InstantAIGate.Client.Chat;

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using InstantAIGate.Client.Context;
using InstantAIGate.Client.Transport;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Exceptions;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

/// <summary>
/// SignalR-backed <see cref="IChatClient"/> and <see cref="IChatDiagnosticsClient"/> implementation
/// that delegates KV-cache session lifecycle management to an <see cref="IChatContextStrategy"/>
/// while streaming token deltas through an unbounded <see cref="Channel{T}"/>.
/// <para>
/// STREAM TERMINATION (defect D5): the authoritative end-of-stream signal is a terminal push
/// callback (ReceiveTokenDelta with IsDone, ReceiveError, ReceiveContextOverflow,
/// ReceiveSessionClosed) or a connection lifecycle event — NOT the return of the SendPromptDelta
/// RPC. RPC completion does not guarantee that callbacks emitted before the return were already
/// processed by the client, so completing the channel on RPC return can silently drop in-flight
/// tokens or swallow a terminal error. The transport therefore waits for the terminal marker
/// after a normal RPC return, bounded by <see cref="Configuration.GatewayOptions.StreamCompletionGracePeriod"/>.
/// </para>
/// <para>
/// MULTIPLEXING &amp; CANCELLATION (ADR-0001 G1/G2): operational errors arrive as session-addressed
/// <see cref="GatewayErrorEnvelope"/> payloads, so distinct sessions safely multiplex a single
/// <see cref="IGatewayConnection"/> in parallel without cross-faulting. Only turns within the same
/// <see cref="GatewayChatClient"/> instance are serialized. When the caller cancels a streaming
/// turn, a best-effort <c>CancelGeneration</c> RPC is dispatched on the connected hub so the
/// server halts native decoding gracefully without destroying the session KV-cache.
/// </para>
/// </summary>
public sealed class GatewayChatClient : IChatClient, IChatDiagnosticsClient
{
    private static readonly TimeSpan CancelNotificationTimeout = TimeSpan.FromSeconds(2);

    private readonly IGatewayConnection _connection;
    private readonly IChatContextStrategy _strategy;
    private readonly ILogger<GatewayChatClient> _logger;
    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private HubConnection? _lastHub;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="GatewayChatClient"/> class.
    /// </summary>
    /// <param name="connection">The shared SignalR gateway connection.</param>
    /// <param name="strategy">The KV-cache context strategy governing session lifecycle.</param>
    /// <param name="logger">The logger for chat transport diagnostics.</param>
    public GatewayChatClient(
        IGatewayConnection connection,
        IChatContextStrategy strategy,
        ILogger<GatewayChatClient> logger)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(strategy);
        ArgumentNullException.ThrowIfNull(logger);
        _connection = connection;
        _strategy = strategy;
        _logger = logger;
        var prefix = string.IsNullOrWhiteSpace(connection.Options.ClientId)
            ? "client"
            : connection.Options.ClientId.Trim();
        SessionId = $"{prefix}-{Guid.NewGuid():N}";
    }

    /// <inheritdoc />
    public string SessionId { get; }

    /// <inheritdoc />
    public async Task<string> CompleteAsync(ChatMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var builder = new StringBuilder();
        await StreamAsync(
            message,
            token =>
            {
                builder.Append(token);
                return Task.CompletedTask;
            },
            cancellationToken).ConfigureAwait(false);
        return builder.ToString();
    }

    /// <inheritdoc />
    public Task StreamAsync(
        ChatMessage message,
        Func<string, Task> onToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(onToken);
        return StreamCoreAsync(
            message,
            delta => !string.IsNullOrEmpty(delta.Content)
                ? onToken(delta.Content)
                : Task.CompletedTask,
            cancellationToken);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatTokenDelta> StreamDetailedAsync(
        ChatMessage message,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var channel = Channel.CreateUnbounded<ChatTokenDelta>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        Task pump = PumpDetailedAsync(message, channel.Writer, cancellationToken);
        try
        {
            await foreach (ChatTokenDelta delta in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return delta;
            }
        }
        finally
        {
            await pump.ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<ChatTurnResult> CompleteDetailedAsync(ChatMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var builder = new StringBuilder();
        string? finishReason = null;
        await foreach (ChatTokenDelta delta in StreamDetailedAsync(message, cancellationToken).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(delta.Content))
            {
                builder.Append(delta.Content);
            }

            if (delta.IsDone)
            {
                finishReason = delta.FinishReason;
            }
        }

        int pastTokens = await ReadPastTokensAsync(cancellationToken).ConfigureAwait(false);
        return new ChatTurnResult(builder.ToString(), finishReason, pastTokens);
    }

    /// <summary>
    /// Bridges the detailed delta stream into a channel so the enumerator can be cancelled or
    /// disposed without orphaning the in-flight turn; terminal failures surface through the channel.
    /// WHY THE EXPLICIT PROJECTION: the core pump transports wire deltas (SessionTokenDelta), while
    /// the diagnostics surface exposes the SDK-level ChatTokenDelta record; mapping here keeps a
    /// single pump implementation (DRY) without leaking wire types into the public contract.
    /// </summary>
    private async Task PumpDetailedAsync(
        ChatMessage message,
        ChannelWriter<ChatTokenDelta> writer,
        CancellationToken cancellationToken)
    {
        Exception? terminalException = null;
        try
        {
            await StreamCoreAsync(
                message,
                delta =>
                {
                    writer.TryWrite(new ChatTokenDelta(delta.Content, delta.IsDone, delta.FinishReason));
                    return Task.CompletedTask;
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            terminalException = ex;
        }
        finally
        {
            writer.TryComplete(terminalException);
        }
    }

    /// <summary>
    /// Executes one streaming turn for this session: subscribes session-filtered push callbacks,
    /// dispatches the prompt concurrently with consumption (D5), notifies the server via
    /// <c>CancelGeneration</c> on local cancellation (G1), drains deltas through the caller
    /// callback, and seals the session through the strategy.
    /// WHY A SINGLE CORE: the string stream and the detailed stream differ only in projection, so
    /// one pump keeps termination, cancellation, and sealing semantics identical for both surfaces.
    /// </summary>
    private async Task StreamCoreAsync(
        ChatMessage message,
        Func<SessionTokenDelta, Task> onDelta,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(onDelta);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _turnLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await _connection.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
            var hub = await _connection.GetConnectedHubAsync(cancellationToken).ConfigureAwait(false);
            _lastHub = hub;

            var scope = new ChatSessionScope(SessionId, _connection.Options.LlmRepoId, hub);
            var channel = Channel.CreateUnbounded<SessionTokenDelta>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
            var terminalMarker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var tokenSubscription = hub.On<SessionTokenDelta>(
                GatewayHubMethods.ReceiveTokenDelta,
                delta =>
                {
                    if (!string.Equals(delta.SessionId, SessionId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    if (!string.IsNullOrEmpty(delta.Content) || delta.IsDone)
                    {
                        channel.Writer.TryWrite(delta);
                    }

                    if (delta.IsDone)
                    {
                        channel.Writer.TryComplete();
                        terminalMarker.TrySetResult();
                    }
                });

            using var errorSubscription = hub.On<GatewayErrorEnvelope>(
                GatewayHubMethods.ReceiveError,
                envelope =>
                {
                    if (envelope is null)
                    {
                        return;
                    }

                    if (!string.IsNullOrEmpty(envelope.SessionId)
                        && !string.Equals(envelope.SessionId, SessionId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    channel.Writer.TryComplete(GatewayOperationException.FromEnvelope(envelope));
                    terminalMarker.TrySetResult();
                });

            using var overflowSubscription = hub.On<ContextOverflowReport>(
                GatewayHubMethods.ReceiveContextOverflow,
                report =>
                {
                    if (!string.Equals(report.SessionId, SessionId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    channel.Writer.TryComplete(report.ToException());
                    terminalMarker.TrySetResult();
                });

            using var sessionClosedSubscription = hub.On<string>(
                GatewayHubMethods.ReceiveSessionClosed,
                sessionId =>
                {
                    if (!string.Equals(sessionId, SessionId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    channel.Writer.TryComplete(new IOException(
                        $"Gateway closed session '{SessionId}' while inference was in flight. " +
                        "The response may be incomplete."));
                    terminalMarker.TrySetResult();
                });

            Task OnClosed(Exception? error)
            {
                var ex = error ?? new IOException("SignalR connection closed while streaming inference tokens.");
                channel.Writer.TryComplete(ex);
                terminalMarker.TrySetResult();
                return Task.CompletedTask;
            }

            Task OnReconnected(string? _)
            {
                channel.Writer.TryComplete(
                    new IOException("SignalR connection reconnected mid-stream; in-flight inference was interrupted."));
                terminalMarker.TrySetResult();
                return Task.CompletedTask;
            }

            hub.Closed += OnClosed;
            hub.Reconnected += OnReconnected;

            var turnObserver = _strategy as IChatTurnObserver;
            turnObserver?.OnTurnStarting(message);
            StringBuilder? turnText = turnObserver is null ? null : new StringBuilder();

            await _strategy.PrepareTurnAsync(scope, cancellationToken).ConfigureAwait(false);

            int cancelNotified = 0;
            var cancelNotificationDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            void TriggerCancelNotification()
            {
                if (Interlocked.Exchange(ref cancelNotified, 1) == 0)
                {
                    _ = SendCancelNotificationAsync(hub, SessionId, cancelNotificationDone);
                }
            }

            using var cancelRegistration = cancellationToken.Register(TriggerCancelNotification);

            Task sendTask = InvokeSendPromptDeltaAsync(
                hub,
                SessionId,
                message,
                channel.Writer,
                terminalMarker.Task,
                _connection.Options.StreamCompletionGracePeriod,
                cancellationToken);

            try
            {
                await foreach (SessionTokenDelta delta in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    turnText?.Append(delta.Content);
                    await onDelta(delta).ConfigureAwait(false);
                }

                await sendTask.ConfigureAwait(false);
                if (turnObserver is not null && turnText is not null)
                {
                    turnObserver.OnTurnCompleted(turnText.ToString());
                }
            }
            finally
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    TriggerCancelNotification();
                    await cancelNotificationDone.Task.ConfigureAwait(false);
                }

                hub.Closed -= OnClosed;
                hub.Reconnected -= OnReconnected;
                channel.Writer.TryComplete();
                try
                {
                    await sendTask.ConfigureAwait(false);
                }
                catch
                {
                }

                try
                {
                    await _strategy.SealTurnAsync(scope, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to seal session {SessionId} during cleanup.", SessionId);
                }
            }
        }
        finally
        {
            _turnLock.Release();
        }
    }

    private static async Task SendCancelNotificationAsync(
        HubConnection hub,
        string sessionId,
        TaskCompletionSource completed)
    {
        try
        {
            if (hub.State != HubConnectionState.Connected)
            {
                return;
            }

            using var timeoutCts = new CancellationTokenSource(CancelNotificationTimeout);
            await hub.InvokeAsync(
                GatewayHubMethods.CancelGeneration,
                sessionId,
                timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            completed.TrySetResult();
        }
    }

    /// <summary>
    /// Runs <c>SendPromptDelta</c> concurrently with channel consumption so token deltas stream
    /// in real time while the server hub awaits the inference loop.
    /// <para>
    /// DEFECT D5 FIX: a normal RPC return is NOT proof that all pushed callbacks were processed.
    /// Completing the channel immediately on return can silently drop in-flight tokens or swallow
    /// a terminal error, because <see cref="ChannelWriter{T}.TryComplete"/> honors only the first
    /// call. The terminal marker (set by the push handlers) is therefore the authoritative
    /// end-of-stream signal: after a normal return the pump waits for it, and only the configured
    /// grace period bounds a server that returns without ever emitting a marker — converting a
    /// potential hang into a loud failure. A faulted invocation still completes the channel
    /// immediately so the reader never hangs.
    /// </para>
    /// </summary>
    private static async Task InvokeSendPromptDeltaAsync(
        HubConnection hub,
        string sessionId,
        ChatMessage message,
        ChannelWriter<SessionTokenDelta> writer,
        Task terminalMarker,
        TimeSpan completionGrace,
        CancellationToken cancellationToken)
    {
        try
        {
            await hub.InvokeAsync(
                GatewayHubMethods.SendPromptDelta,
                sessionId,
                message,
                cancellationToken).ConfigureAwait(false);
            await WaitForTerminalMarkerAsync(terminalMarker, completionGrace, sessionId, cancellationToken)
                .ConfigureAwait(false);
            writer.TryComplete();
        }
        catch (Exception ex)
        {
            writer.TryComplete(ex);
            throw;
        }
    }

    /// <summary>
    /// Waits for the authoritative terminal marker after a normal RPC return. Returns immediately
    /// when the marker is already set (the common path). Throws <see cref="IOException"/> only when
    /// the grace period elapses with no terminal callback, indicating the server violated the
    /// streaming contract; this prevents a silent hang without masking in-flight callbacks.
    /// </summary>
    private static async Task WaitForTerminalMarkerAsync(
        Task terminalMarker,
        TimeSpan completionGrace,
        string sessionId,
        CancellationToken cancellationToken)
    {
        Task delay = Task.Delay(completionGrace, cancellationToken);
        Task completed = await Task.WhenAny(terminalMarker, delay).ConfigureAwait(false);
        if (completed == terminalMarker)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new IOException(
            $"Gateway returned from SendPromptDelta for session '{sessionId}' without a terminal " +
            $"stream marker within {completionGrace.TotalSeconds:F0}s. The response may be incomplete.");
    }

    /// <summary>
    /// Reads the session's cached token count after the turn has sealed.
    /// WHY AN EXTRA RPC: the Data Plane push contract carries no token accounting, so PastTokens
    /// can only be observed by querying the gateway; this is the single documented additional
    /// round-trip of the diagnostics contract (C4).
    /// </summary>
    private async Task<int> ReadPastTokensAsync(CancellationToken cancellationToken)
    {
        HubConnection hub = await _connection.GetConnectedHubAsync(cancellationToken).ConfigureAwait(false);
        return await hub.InvokeAsync<int>(
            GatewayHubMethods.GetSessionTokenCount,
            SessionId,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _turnLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_lastHub is { State: HubConnectionState.Connected })
            {
                var scope = new ChatSessionScope(SessionId, _connection.Options.LlmRepoId, _lastHub);
                try
                {
                    await _strategy.CloseAsync(scope, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to close session {SessionId} during disposal.", SessionId);
                }
            }
        }
        finally
        {
            _turnLock.Release();
            _turnLock.Dispose();
        }
    }

    private sealed record ChatSessionScope(string SessionId, string RepoId, HubConnection Hub) : IChatSessionScope;
}
