namespace InstantAIGate.Core.Tests.Session;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Dtos.Status;
using InstantAIGate.Core.Interfaces.Inference;
using InstantAIGate.Core.Interfaces.Native;
using InstantAIGate.Core.Services.Inference;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

public sealed class SessionNetworkResilienceTests : IDisposable
{
    private const string RepoId = "qwen3-vl-8b-instruct";
    private readonly List<IDisposable> _disposables = new();

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(3);
        DateTime deadline = DateTime.UtcNow + limit;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                break;
            }
            await Task.Delay(10);
        }
    }

    private (ModelManager ModelManager, ConcurrentBag<bool> DisposedSuppressFlags) CreateStubModelManager(
        int maxContexts = 2,
        string repoId = RepoId)
    {
        var disposedSuppressFlags = new ConcurrentBag<bool>();
        var provider = new Mock<IModelProvider>();
        var locator = new Mock<IModelLocator>();
        var queue = new Mock<IQueueManager>();

        locator
            .Setup(l => l.ResolvePathsAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedModelPaths("/fake/model.gguf", null, 1024));
        provider
            .Setup(p => p.InitializeAsync(It.IsAny<ModelSettings>(), It.IsAny<ResolvedModelPaths>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        provider
            .Setup(p => p.GetInferenceContextAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var handle = new Mock<IContextHandle>().Object;
                var textCtx = new ModelContext(handle, (_, suppress) => disposedSuppressFlags.Add(suppress));
                return new InferenceContext(textCtx, null);
            });

        var modelManager = new ModelManager(
            provider.Object,
            locator.Object,
            queue.Object,
            NullLogger<ModelManager>.Instance);
        _disposables.Add(modelManager);

        modelManager.LoadModelAsync(new ModelSettings
        {
            RepoId = repoId,
            ContextSize = 8192,
            KvCacheQuantization = "Q8_0",
            FlashAttention = true,
            MaxContexts = maxContexts,
            GpuLayerCount = 99,
            Type = ModelType.Vlm
        }).GetAwaiter().GetResult();

        return (modelManager, disposedSuppressFlags);
    }

    [Fact]
    public async Task ReconnectRace_NewConnectionJoinsBeforeStaleDisconnectArrives_DoesNotArmGraceOrEvict()
    {
        var (modelManager, _) = CreateStubModelManager();
        var backend = new Mock<IBackendFacade>();
        var time = new FakeTimeProvider();
        var sessionManager = new SessionInferenceManager(
            modelManager,
            backend.Object,
            NullLogger<SessionInferenceManager>.Instance,
            time,
            idleTimeout: TimeSpan.FromMinutes(10),
            disconnectGracePeriod: TimeSpan.FromSeconds(30));
        _disposables.Add(sessionManager);

        var request = new SessionStartRequest("argon-race", RepoId);
        await sessionManager.CreateSessionAsync(request, connectionId: "conn-1");
        sessionManager.UpdatePastTokensCount("argon-race", 250);

        // Client reconnects quickly on a new socket BEFORE the server notices conn-1 dropped.
        await sessionManager.CreateSessionAsync(request, connectionId: "conn-2");

        // Stale OnDisconnectedAsync for conn-1 fires later due to SignalR ClientTimeoutInterval.
        sessionManager.NotifyConnectionDisconnected("conn-1");

        // Advance well beyond grace period.
        time.Advance(TimeSpan.FromSeconds(60));
        await Task.Delay(50);

        Assert.True(sessionManager.TryGetSessionRepoId("argon-race", out _));
        Assert.Equal(250, sessionManager.GetPastTokensCount("argon-race"));

        SessionTelemetryDto telemetry = Assert.Single(sessionManager.GetSessionsTelemetry());
        Assert.Equal(SessionStateType.Idle, telemetry.State);
        Assert.Equal("conn-2", telemetry.BoundConnectionId);
    }

    [Fact]
    public async Task RapidNetworkFlapping_MultipleDisconnectReconnectCycles_PreservesSessionAndCancelsOldTimers()
    {
        var (modelManager, _) = CreateStubModelManager();
        var backend = new Mock<IBackendFacade>();
        var time = new FakeTimeProvider();
        var sessionManager = new SessionInferenceManager(
            modelManager,
            backend.Object,
            NullLogger<SessionInferenceManager>.Instance,
            time,
            idleTimeout: TimeSpan.FromMinutes(10),
            disconnectGracePeriod: TimeSpan.FromSeconds(30));
        _disposables.Add(sessionManager);

        var request = new SessionStartRequest("argon-flap", RepoId);
        await sessionManager.CreateSessionAsync(request, connectionId: "conn-0");
        sessionManager.UpdatePastTokensCount("argon-flap", 128);

        for (int i = 1; i <= 4; i++)
        {
            sessionManager.NotifyConnectionDisconnected($"conn-{i - 1}");
            Assert.Equal(
                SessionStateType.DisconnectedGracePeriod,
                Assert.Single(sessionManager.GetSessionsTelemetry()).State);

            // Reconnect before 30s grace expires.
            time.Advance(TimeSpan.FromSeconds(20));
            await sessionManager.CreateSessionAsync(request, connectionId: $"conn-{i}");
        }

        // Advance 45s after the last reconnect (more than any prior grace timer).
        time.Advance(TimeSpan.FromSeconds(45));
        await Task.Delay(50);

        Assert.True(sessionManager.TryGetSessionRepoId("argon-flap", out _));
        Assert.Equal(128, sessionManager.GetPastTokensCount("argon-flap"));
        SessionTelemetryDto telemetry = Assert.Single(sessionManager.GetSessionsTelemetry());
        Assert.Equal(SessionStateType.Idle, telemetry.State);
        Assert.Equal("conn-4", telemetry.BoundConnectionId);
    }

    [Fact]
    public async Task MultiplexedConnection_DisconnectArmsGraceForAllSessions_ReconnectingOneEvictsOnlyAbandoned()
    {
        var (modelManager, _) = CreateStubModelManager(maxContexts: 2);
        var backend = new Mock<IBackendFacade>();
        var time = new FakeTimeProvider();
        var sessionManager = new SessionInferenceManager(
            modelManager,
            backend.Object,
            NullLogger<SessionInferenceManager>.Instance,
            time,
            idleTimeout: TimeSpan.FromMinutes(10),
            disconnectGracePeriod: TimeSpan.FromSeconds(30));
        _disposables.Add(sessionManager);

        await sessionManager.CreateSessionAsync(new SessionStartRequest("s-keep", RepoId), connectionId: "shared-conn");
        await sessionManager.CreateSessionAsync(new SessionStartRequest("s-drop", RepoId), connectionId: "shared-conn");

        await sessionManager.GetOrCreateContextAsync("s-keep");
        await sessionManager.GetOrCreateContextAsync("s-drop");
        Assert.Equal(2, modelManager.GetMetrics().ActiveLeases);

        sessionManager.NotifyConnectionDisconnected("shared-conn");
        time.Advance(TimeSpan.FromSeconds(10));

        // Client only resumes s-keep on the new connection.
        await sessionManager.CreateSessionAsync(new SessionStartRequest("s-keep", RepoId), connectionId: "new-conn");

        // Advance past the 30s grace period for s-drop.
        time.Advance(TimeSpan.FromSeconds(25));
        await WaitUntilAsync(() => !sessionManager.TryGetSessionRepoId("s-drop", out _));

        Assert.True(sessionManager.TryGetSessionRepoId("s-keep", out _));
        Assert.False(sessionManager.TryGetSessionRepoId("s-drop", out _));
        Assert.Equal(1, modelManager.GetMetrics().ActiveLeases);
    }

    [Fact]
    public async Task ReleaseSession_WhileGenerationInFlight_CancelsActiveTurnBeforeAwaitingGate_NoDeadlock()
    {
        var (modelManager, disposedSuppressFlags) = CreateStubModelManager(maxContexts: 1);
        var backend = new Mock<IBackendFacade>();
        var time = new FakeTimeProvider();
        var sessionManager = new SessionInferenceManager(
            modelManager,
            backend.Object,
            NullLogger<SessionInferenceManager>.Instance,
            time);
        _disposables.Add(sessionManager);

        const string sessionId = "s-force-kill";
        await sessionManager.CreateSessionAsync(new SessionStartRequest(sessionId, RepoId), connectionId: "conn-1");
        await sessionManager.GetOrCreateContextAsync(sessionId);

        IDisposable executionGate = await sessionManager.AcquireSessionExecutionGateAsync(sessionId);
        TurnCancellationScope turnScope = sessionManager.BeginTurnCancellation(sessionId);

        // Simulate admin ForceKillSessionAsync while native llama_decode holds ExecutionGate.
        Task releaseTask = sessionManager.ReleaseSessionAsync(sessionId, destroySlot: true);

        // ReleaseSessionAsync MUST signal cancellation immediately without waiting for the gate first.
        await WaitUntilAsync(() => turnScope.IsTurnCancellationRequested);
        Assert.True(turnScope.IsTurnCancellationRequested);
        Assert.True(turnScope.Token.IsCancellationRequested);
        Assert.False(releaseTask.IsCompleted);

        // Native loop observes turnScope.Token and exits cleanly, releasing the gate.
        turnScope.Dispose();
        executionGate.Dispose();

        await releaseTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(sessionManager.TryGetSessionRepoId(sessionId, out _));
        Assert.Equal(0, modelManager.GetMetrics().ActiveLeases);
        Assert.Contains(true, disposedSuppressFlags);
    }

    [Fact]
    public async Task DisconnectGraceExpires_WhileTurnLagsBeyondGrace_CancelsTurnAndReclaimsSlotWithoutDeadlock()
    {
        var (modelManager, _) = CreateStubModelManager(maxContexts: 1);
        var backend = new Mock<IBackendFacade>();
        var time = new FakeTimeProvider();
        var sessionManager = new SessionInferenceManager(
            modelManager,
            backend.Object,
            NullLogger<SessionInferenceManager>.Instance,
            time,
            idleTimeout: TimeSpan.FromMinutes(10),
            disconnectGracePeriod: TimeSpan.FromSeconds(30));
        _disposables.Add(sessionManager);

        const string sessionId = "s-lagging-turn";
        await sessionManager.CreateSessionAsync(new SessionStartRequest(sessionId, RepoId), connectionId: "conn-lag");
        await sessionManager.GetOrCreateContextAsync(sessionId);

        IDisposable executionGate = await sessionManager.AcquireSessionExecutionGateAsync(sessionId);
        TurnCancellationScope turnScope = sessionManager.BeginTurnCancellation(sessionId);

        // Network drops while generation is still stuck in a slow native batch.
        sessionManager.NotifyConnectionDisconnected("conn-lag");
        time.Advance(TimeSpan.FromSeconds(35));

        // Grace eviction signals active turn cancellation instead of deadlocking forever.
        await WaitUntilAsync(() => turnScope.IsTurnCancellationRequested);
        Assert.True(turnScope.IsTurnCancellationRequested);

        turnScope.Dispose();
        executionGate.Dispose();

        await WaitUntilAsync(() => modelManager.GetMetrics().ActiveLeases == 0);
        Assert.False(sessionManager.TryGetSessionRepoId(sessionId, out _));
        Assert.Equal(0, modelManager.GetMetrics().ActiveLeases);
    }

    [Fact]
    public async Task CancelActiveGeneration_WorksWhileExecutionGateIsHeld_AndPreservesSessionState()
    {
        var (modelManager, _) = CreateStubModelManager(maxContexts: 1);
        var backend = new Mock<IBackendFacade>();
        var time = new FakeTimeProvider();
        var sessionManager = new SessionInferenceManager(
            modelManager,
            backend.Object,
            NullLogger<SessionInferenceManager>.Instance,
            time);
        _disposables.Add(sessionManager);

        const string sessionId = "s-graceful-stop";
        await sessionManager.CreateSessionAsync(new SessionStartRequest(sessionId, RepoId), connectionId: "conn-1");
        sessionManager.UpdatePastTokensCount(sessionId, 77);
        await sessionManager.GetOrCreateContextAsync(sessionId);

        using (await sessionManager.AcquireSessionExecutionGateAsync(sessionId))
        using (TurnCancellationScope turnScope = sessionManager.BeginTurnCancellation(sessionId))
        {
            Assert.Equal(SessionStateType.Generating, Assert.Single(sessionManager.GetSessionsTelemetry()).State);

            bool signaled = sessionManager.CancelActiveGeneration(sessionId);

            Assert.True(signaled);
            Assert.True(turnScope.IsTurnCancellationRequested);
            Assert.True(turnScope.Token.IsCancellationRequested);
        }

        // Session and its KV-cache remain intact after graceful Stop.
        Assert.True(sessionManager.TryGetSessionRepoId(sessionId, out _));
        Assert.Equal(77, sessionManager.GetPastTokensCount(sessionId));
        Assert.Equal(1, modelManager.GetMetrics().ActiveLeases);
        Assert.Equal(SessionStateType.Idle, Assert.Single(sessionManager.GetSessionsTelemetry()).State);
    }

    [Fact]
    public async Task UnbindConnection_PreventsSubsequentDisconnectFromArmingGracePeriod()
    {
        var (modelManager, _) = CreateStubModelManager();
        var backend = new Mock<IBackendFacade>();
        var time = new FakeTimeProvider();
        var sessionManager = new SessionInferenceManager(
            modelManager,
            backend.Object,
            NullLogger<SessionInferenceManager>.Instance,
            time,
            disconnectGracePeriod: TimeSpan.FromSeconds(30));
        _disposables.Add(sessionManager);

        await sessionManager.CreateSessionAsync(new SessionStartRequest("s-unbound", RepoId), connectionId: "conn-1");
        sessionManager.UnbindConnection("s-unbound");

        sessionManager.NotifyConnectionDisconnected("conn-1");
        time.Advance(TimeSpan.FromSeconds(45));
        await Task.Delay(50);

        Assert.True(sessionManager.TryGetSessionRepoId("s-unbound", out _));
        Assert.Equal(SessionStateType.Idle, Assert.Single(sessionManager.GetSessionsTelemetry()).State);
    }

    [Fact]
    public async Task EvictInactiveSessionsForModel_EvictsIdleAndDisconnected_PreservesGeneratingAndOtherModels()
    {
        var (modelManager, disposedSuppressFlags) = CreateStubModelManager(maxContexts: 4, repoId: RepoId);
        await modelManager.LoadModelAsync(new ModelSettings
        {
            RepoId = "other-model",
            ContextSize = 4096,
            KvCacheQuantization = "Q8_0",
            FlashAttention = true,
            MaxContexts = 2,
            GpuLayerCount = 99,
            Type = ModelType.Llm
        });

        var backend = new Mock<IBackendFacade>();
        var time = new FakeTimeProvider();
        var store = new InMemoryKvCacheSnapshotStore(
            Options.Create(new KvCacheOffloadSettings()),
            time);
        var sessionManager = new SessionInferenceManager(
            modelManager,
            backend.Object,
            NullLogger<SessionInferenceManager>.Instance,
            time,
            kvCacheSnapshotStore: store);
        _disposables.Add(sessionManager);

        // Seed hibernated snapshots for both models.
        store.TryStore("s-hibernated-target", new KvCacheSnapshotFingerprint(RepoId, 8192, "Q8_0", true), new byte[64], 30, [1]);
        store.TryStore("s-hibernated-other", new KvCacheSnapshotFingerprint("other-model", 4096, "Q8_0", true), new byte[64], 30, [2]);

        await sessionManager.CreateSessionAsync(new SessionStartRequest("s-idle", RepoId), connectionId: "c1");
        await sessionManager.CreateSessionAsync(new SessionStartRequest("s-grace", RepoId), connectionId: "c2");
        await sessionManager.CreateSessionAsync(new SessionStartRequest("s-generating", RepoId), connectionId: "c3");
        await sessionManager.CreateSessionAsync(new SessionStartRequest("s-other", "other-model"), connectionId: "c4");

        await sessionManager.GetOrCreateContextAsync("s-idle");
        await sessionManager.GetOrCreateContextAsync("s-grace");
        await sessionManager.GetOrCreateContextAsync("s-generating");
        await sessionManager.GetOrCreateContextAsync("s-other");

        sessionManager.NotifyConnectionDisconnected("c2");

        using (await sessionManager.AcquireSessionExecutionGateAsync("s-generating"))
        using (sessionManager.BeginTurnCancellation("s-generating"))
        {
            int evicted = await sessionManager.EvictInactiveSessionsForModelAsync(RepoId, destroySlot: true);
            Assert.Equal(2, evicted);
        }

        Assert.False(sessionManager.TryGetSessionRepoId("s-idle", out _));
        Assert.False(sessionManager.TryGetSessionRepoId("s-grace", out _));
        Assert.True(sessionManager.TryGetSessionRepoId("s-generating", out _));
        Assert.True(sessionManager.TryGetSessionRepoId("s-other", out _));
        Assert.False(store.Contains("s-hibernated-target"));
        Assert.True(store.Contains("s-hibernated-other"));
        Assert.Equal(2, disposedSuppressFlags.Count(f => f));
    }

    [Fact]
    public async Task InvalidateContext_WhileHoldingExecutionGate_DestroysFaultedContextWithoutDeadlockAndPurgesSnapshot()
    {
        var (modelManager, disposedSuppressFlags) = CreateStubModelManager(maxContexts: 1);
        var backend = new Mock<IBackendFacade>();
        var time = new FakeTimeProvider();
        var store = new InMemoryKvCacheSnapshotStore(
            Options.Create(new KvCacheOffloadSettings()),
            time);
        var sessionManager = new SessionInferenceManager(
            modelManager,
            backend.Object,
            NullLogger<SessionInferenceManager>.Instance,
            time,
            kvCacheSnapshotStore: store);
        _disposables.Add(sessionManager);

        const string sessionId = "s-faulted";
        await sessionManager.CreateSessionAsync(new SessionStartRequest(sessionId, RepoId), connectionId: "c1");
        await sessionManager.GetOrCreateContextAsync(sessionId);
        sessionManager.UpdatePastTokensCount(sessionId, 120);
        sessionManager.AppendSessionTokens(sessionId, [1, 2, 3]);
        store.TryStore(sessionId, new KvCacheSnapshotFingerprint(RepoId, 8192, "Q8_0", true), new byte[64], 120, [1, 2, 3]);

        // Caller already owns ExecutionGate (simulating LlamaInference SEH recovery).
        using (await sessionManager.AcquireSessionExecutionGateAsync(sessionId))
        {
            await sessionManager.InvalidateContextAsync(sessionId).WaitAsync(TimeSpan.FromSeconds(2));
        }

        Assert.Equal(0, modelManager.GetMetrics().ActiveLeases);
        Assert.Equal(0, sessionManager.GetPastTokensCount(sessionId));
        Assert.Empty(sessionManager.GetSessionPrefixTokens(sessionId));
        Assert.False(store.Contains(sessionId));
        Assert.Contains(true, disposedSuppressFlags);
    }

    public void Dispose()
    {
        foreach (IDisposable disposable in _disposables)
        {
            disposable.Dispose();
        }
        _disposables.Clear();
    }
}