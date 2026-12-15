namespace InstantAIGate.Core.Tests.Session;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Exceptions;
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

public sealed class SessionHibernationTests : IDisposable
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

    private (ModelManager ModelManager, Mock<IModelProvider> ProviderMock, ConcurrentBag<bool> DisposedSuppressFlags)
        CreateModelManager(int maxContexts = 1, string repoId = RepoId)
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

        return (modelManager, provider, disposedSuppressFlags);
    }

    private static Mock<IBackendFacade> CreateStatefulBackendMock(byte[]? exportedPayload = null)
    {
        byte[] payload = exportedPayload ?? [0xDE, 0xAD, 0xBE, 0xEF, 1, 2, 3, 4];
        var backend = new Mock<IBackendFacade>();
        backend
            .Setup(b => b.ExportSequenceState(It.IsAny<IContextHandle>(), 0, It.IsAny<long>()))
            .Returns(payload);
        backend
            .Setup(b => b.ImportSequenceState(It.IsAny<IContextHandle>(), 0, It.IsAny<byte[]>()))
            .Returns(true);
        backend
            .Setup(b => b.RemoveContextMemoryRange(It.IsAny<IContextHandle>(), 0, It.IsAny<int>(), It.IsAny<int>()))
            .Returns(true);
        backend
            .Setup(b => b.CanShiftContextMemory(It.IsAny<IContextHandle>()))
            .Returns(true);
        return backend;
    }

    [Fact]
    public async Task IdleTimeout_HibernatesSessionToRam_ReleasesVram_AndRestoresTransparentlyOnNextUse()
    {
        var (modelManager, _, disposedSuppressFlags) = CreateModelManager(maxContexts: 1);
        var backend = CreateStatefulBackendMock();
        var time = new FakeTimeProvider();
        var store = new InMemoryKvCacheSnapshotStore(
            Options.Create(new KvCacheOffloadSettings { SnapshotTtlMinutes = 30 }),
            time);
        var sessionManager = new SessionInferenceManager(
            modelManager,
            backend.Object,
            NullLogger<SessionInferenceManager>.Instance,
            time,
            idleTimeout: TimeSpan.FromMinutes(3),
            disconnectGracePeriod: TimeSpan.FromSeconds(30),
            kvCacheSnapshotStore: store);
        _disposables.Add(sessionManager);

        const string sessionId = "argon-idle-hibernate";
        await sessionManager.CreateSessionAsync(new SessionStartRequest(sessionId, RepoId), connectionId: "conn-1");
        await sessionManager.GetOrCreateContextAsync(sessionId);
        sessionManager.UpdatePastTokensCount(sessionId, 350);
        sessionManager.AppendSessionTokens(sessionId, [10, 20, 30]);
        Assert.Equal(1, modelManager.GetMetrics().ActiveLeases);

        // Exceed idle timeout -> session must hibernate to RAM instead of being destroyed.
        time.Advance(TimeSpan.FromMinutes(4));
        await sessionManager.CleanupIdleSessionsAsync();

        Assert.True(sessionManager.TryGetSessionRepoId(sessionId, out _));
        Assert.Equal(0, modelManager.GetMetrics().ActiveLeases);
        Assert.True(store.Contains(sessionId));
        Assert.Equal(350, sessionManager.GetPastTokensCount(sessionId));
        Assert.Contains(false, disposedSuppressFlags); // returned cleanly to pool

        // Next inference turn transparently wakes up the KV-cache from RAM to VRAM.
        InferenceContext restoredCtx = await sessionManager.GetOrCreateContextAsync(sessionId);
        Assert.NotNull(restoredCtx);
        Assert.Equal(1, modelManager.GetMetrics().ActiveLeases);
        Assert.False(store.Contains(sessionId));
        Assert.Equal(350, sessionManager.GetPastTokensCount(sessionId));
        Assert.Equal(new[] { 10, 20, 30 }, sessionManager.GetSessionPrefixTokens(sessionId));
        backend.Verify(b => b.ImportSequenceState(restoredCtx.TextContext.Handle, 0, It.IsAny<byte[]>()), Times.Once);
    }

    [Fact]
    public async Task DisconnectGraceExpired_HibernatesToRam_AndLateClientReconnectRestoresWithoutRedecode()
    {
        var (modelManager, _, _) = CreateModelManager(maxContexts: 1);
        var backend = CreateStatefulBackendMock();
        var time = new FakeTimeProvider();
        var store = new InMemoryKvCacheSnapshotStore(
            Options.Create(new KvCacheOffloadSettings { SnapshotTtlMinutes = 30 }),
            time);
        var sessionManager = new SessionInferenceManager(
            modelManager,
            backend.Object,
            NullLogger<SessionInferenceManager>.Instance,
            time,
            idleTimeout: TimeSpan.FromMinutes(3),
            disconnectGracePeriod: TimeSpan.FromSeconds(30),
            kvCacheSnapshotStore: store);
        _disposables.Add(sessionManager);

        var request = new SessionStartRequest("argon-away", RepoId);
        await sessionManager.CreateSessionAsync(request, connectionId: "conn-1");
        await sessionManager.GetOrCreateContextAsync(request.SessionId);
        sessionManager.UpdatePastTokensCount(request.SessionId, 1939);
        sessionManager.AppendSessionTokens(request.SessionId, [1, 2, 3, 4]);

        // Client disconnects (e.g. laptop sleep / tab backgrounded) and stays away past 30s grace.
        sessionManager.NotifyConnectionDisconnected("conn-1");
        time.Advance(TimeSpan.FromSeconds(35));

        await WaitUntilAsync(() => !sessionManager.TryGetSessionRepoId(request.SessionId, out _));
        Assert.Equal(0, modelManager.GetMetrics().ActiveLeases);
        Assert.True(store.Contains(request.SessionId));

        // 5 minutes later Argon reconnects via JoinSession (CreateSessionAsync).
        time.Advance(TimeSpan.FromMinutes(5));
        await sessionManager.CreateSessionAsync(request, connectionId: "conn-2");

        // Token count is immediately visible for client verification, while VRAM stays free until prompt arrives.
        Assert.Equal(1939, sessionManager.GetPastTokensCount(request.SessionId));
        Assert.Equal(0, modelManager.GetMetrics().ActiveLeases);

        // User sends next message -> VRAM context is acquired and state is restored from RAM.
        InferenceContext ctx = await sessionManager.GetOrCreateContextAsync(request.SessionId);
        Assert.NotNull(ctx);
        Assert.Equal(1, modelManager.GetMetrics().ActiveLeases);
        Assert.Equal(1939, sessionManager.GetPastTokensCount(request.SessionId));
        backend.Verify(b => b.ImportSequenceState(ctx.TextContext.Handle, 0, It.IsAny<byte[]>()), Times.Once);
    }

    [Fact]
    public async Task SingleSlotGpu_MaxContexts1_MultiplexesTwoActiveChatsLosslesslyViaRamHibernation()
    {
        var (modelManager, _, _) = CreateModelManager(maxContexts: 1);
        var stateByHandle = new ConcurrentDictionary<IContextHandle, byte[]>();
        var backend = new Mock<IBackendFacade>();
        int exportCounter = 0;

        backend
            .Setup(b => b.ExportSequenceState(It.IsAny<IContextHandle>(), 0, It.IsAny<long>()))
            .Returns((IContextHandle h, int _, long _) =>
            {
                byte tag = (byte)Interlocked.Increment(ref exportCounter);
                byte[] bytes = [tag, 0xAA, 0xBB, 0xCC];
                stateByHandle[h] = bytes;
                return bytes;
            });
        backend
            .Setup(b => b.ImportSequenceState(It.IsAny<IContextHandle>(), 0, It.IsAny<byte[]>()))
            .Returns(true);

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

        await sessionManager.CreateSessionAsync(new SessionStartRequest("chat-a", RepoId), connectionId: "conn-a");
        await sessionManager.CreateSessionAsync(new SessionStartRequest("chat-b", RepoId), connectionId: "conn-b");

        // Chat A warms its KV-cache on the single VRAM slot.
        await sessionManager.GetOrCreateContextAsync("chat-a");
        sessionManager.UpdatePastTokensCount("chat-a", 500);
        Assert.Equal(1, modelManager.GetMetrics().ActiveLeases);

        // Chat B starts a turn -> Chat A is hibernated to RAM and Chat B takes the VRAM slot.
        await sessionManager.GetOrCreateContextAsync("chat-b");
        sessionManager.UpdatePastTokensCount("chat-b", 750);
        Assert.Equal(1, modelManager.GetMetrics().ActiveLeases);
        Assert.True(store.Contains("chat-a"));

        // Chat A resumes -> Chat B is hibernated to RAM and Chat A wakes up losslessly.
        InferenceContext wokenA = await sessionManager.GetOrCreateContextAsync("chat-a");
        Assert.NotNull(wokenA);
        Assert.Equal(1, modelManager.GetMetrics().ActiveLeases);
        Assert.Equal(500, sessionManager.GetPastTokensCount("chat-a"));
        Assert.True(store.Contains("chat-b"));
        Assert.False(store.Contains("chat-a"));
        backend.Verify(b => b.ImportSequenceState(wokenA.TextContext.Handle, 0, It.IsAny<byte[]>()), Times.Once);
    }

    [Fact]
    public async Task MaxContextsSaturated_EvictsDisconnectedEmptySession_ToUnblockNewSession()
    {
        var (modelManager, _, _) = CreateModelManager(maxContexts: 1);
        var backend = CreateStatefulBackendMock();
        var time = new FakeTimeProvider();
        var store = new InMemoryKvCacheSnapshotStore(Options.Create(new KvCacheOffloadSettings()), time);
        var sessionManager = new SessionInferenceManager(
            modelManager,
            backend.Object,
            NullLogger<SessionInferenceManager>.Instance,
            time,
            disconnectGracePeriod: TimeSpan.FromSeconds(300),
            kvCacheSnapshotStore: store);
        _disposables.Add(sessionManager);

        // Disconnected session with 0 past tokens cannot be hibernated; it must be evicted on saturation.
        await sessionManager.CreateSessionAsync(new SessionStartRequest("s-abandoned", RepoId), connectionId: "c-dead");
        await sessionManager.GetOrCreateContextAsync("s-abandoned");
        sessionManager.NotifyConnectionDisconnected("c-dead");

        await sessionManager.CreateSessionAsync(new SessionStartRequest("s-fresh", RepoId), connectionId: "c-live");
        InferenceContext ctxFresh = await sessionManager.GetOrCreateContextAsync("s-fresh");

        Assert.NotNull(ctxFresh);
        Assert.False(sessionManager.TryGetSessionRepoId("s-abandoned", out _));
        Assert.Equal(1, modelManager.GetMetrics().ActiveLeases);
    }

    [Fact]
    public async Task InsufficientVramOnAllocation_HibernatesAndDestroysInactiveVramSlot_ThenRetriesSuccessfully()
    {
        var (modelManager, providerMock, disposedSuppressFlags) = CreateModelManager(maxContexts: 2);
        var backend = CreateStatefulBackendMock();
        var time = new FakeTimeProvider();
        var store = new InMemoryKvCacheSnapshotStore(Options.Create(new KvCacheOffloadSettings()), time);

        int allocationAttempts = 0;
        providerMock
            .Setup(p => p.GetInferenceContextAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                int attempt = Interlocked.Increment(ref allocationAttempts);
                if (attempt == 2)
                {
                    throw new GatewayOperationException(
                        null,
                        GatewayErrorCode.InsufficientVram,
                        "ggml_vulkan: vk::Device::allocateMemory: ErrorOutOfDeviceMemory");
                }

                var handle = new Mock<IContextHandle>().Object;
                var textCtx = new ModelContext(handle, (_, suppress) => disposedSuppressFlags.Add(suppress));
                return new InferenceContext(textCtx, null);
            });

        var sessionManager = new SessionInferenceManager(
            modelManager,
            backend.Object,
            NullLogger<SessionInferenceManager>.Instance,
            time,
            kvCacheSnapshotStore: store);
        _disposables.Add(sessionManager);

        await sessionManager.CreateSessionAsync(new SessionStartRequest("s-holder", RepoId), connectionId: "c1");
        await sessionManager.GetOrCreateContextAsync("s-holder");
        sessionManager.UpdatePastTokensCount("s-holder", 400);
        sessionManager.NotifyConnectionDisconnected("c1");

        // Second session triggers Vulkan OOM on attempt #2; manager hibernates s-holder with destroySlot=true and retries.
        await sessionManager.CreateSessionAsync(new SessionStartRequest("s-new", RepoId), connectionId: "c2");
        InferenceContext ctxNew = await sessionManager.GetOrCreateContextAsync("s-new");

        Assert.NotNull(ctxNew);
        Assert.Equal(3, allocationAttempts);
        Assert.Equal(1, modelManager.GetMetrics().ActiveLeases);
        Assert.True(store.Contains("s-holder")); // s-holder's KV-cache was preserved in RAM
        Assert.Contains(true, disposedSuppressFlags); // physical VRAM handle was destroyed to free device memory
    }

    [Fact]
    public async Task RollbackAndShift_OnHibernatedSession_AutomaticallyWakeUpFromRamBeforeMutating()
    {
        var (modelManager, _, _) = CreateModelManager(maxContexts: 1);
        var backend = CreateStatefulBackendMock();
        var time = new FakeTimeProvider();
        var store = new InMemoryKvCacheSnapshotStore(Options.Create(new KvCacheOffloadSettings()), time);
        var sessionManager = new SessionInferenceManager(
            modelManager,
            backend.Object,
            NullLogger<SessionInferenceManager>.Instance,
            time,
            idleTimeout: TimeSpan.FromMinutes(2),
            kvCacheSnapshotStore: store);
        _disposables.Add(sessionManager);

        const string sessionId = "s-surgery-hibernated";
        await sessionManager.CreateSessionAsync(new SessionStartRequest(sessionId, RepoId), connectionId: "c1");
        await sessionManager.GetOrCreateContextAsync(sessionId);
        sessionManager.UpdatePastTokensCount(sessionId, 100);
        sessionManager.AppendSessionTokens(sessionId, Enumerable.Range(1, 100).ToArray());

        // Hibernate via idle cleanup.
        time.Advance(TimeSpan.FromMinutes(3));
        await sessionManager.CleanupIdleSessionsAsync();
        Assert.Equal(0, modelManager.GetMetrics().ActiveLeases);
        Assert.True(store.Contains(sessionId));

        // Rollback must transparently wake up from RAM first.
        await sessionManager.RollbackToPositionAsync(sessionId, 80);
        Assert.Equal(80, sessionManager.GetPastTokensCount(sessionId));
        Assert.Equal(1, modelManager.GetMetrics().ActiveLeases);
        backend.Verify(b => b.ImportSequenceState(It.IsAny<IContextHandle>(), 0, It.IsAny<byte[]>()), Times.Once);
        backend.Verify(b => b.RemoveContextMemoryRange(It.IsAny<IContextHandle>(), 0, 80, -1), Times.Once);

        // Hibernate again and verify Shift also wakes up transparently.
        time.Advance(TimeSpan.FromMinutes(3));
        await sessionManager.CleanupIdleSessionsAsync();
        Assert.Equal(0, modelManager.GetMetrics().ActiveLeases);

        await sessionManager.ShiftMemoryRangeAsync(sessionId, startPos: 10, count: 20);
        Assert.Equal(60, sessionManager.GetPastTokensCount(sessionId));
        Assert.Equal(1, modelManager.GetMetrics().ActiveLeases);
        backend.Verify(b => b.ShiftContextMemoryRange(It.IsAny<IContextHandle>(), 0, 30, -1, -20), Times.Once);
    }

    [Fact]
    public async Task HibernatedSnapshotEvictedBeforeWakeUp_ThrowsSessionNotFoundAndDoesNotLeakVramLease()
    {
        var (modelManager, _, _) = CreateModelManager(maxContexts: 1);
        var backend = CreateStatefulBackendMock();
        var time = new FakeTimeProvider();
        var store = new InMemoryKvCacheSnapshotStore(
            Options.Create(new KvCacheOffloadSettings { MaxSnapshots = 1, SnapshotTtlMinutes = 30 }),
            time);
        var sessionManager = new SessionInferenceManager(
            modelManager,
            backend.Object,
            NullLogger<SessionInferenceManager>.Instance,
            time,
            idleTimeout: TimeSpan.FromMinutes(2),
            kvCacheSnapshotStore: store);
        _disposables.Add(sessionManager);

        const string sessionId = "s-evicted-ram";
        await sessionManager.CreateSessionAsync(new SessionStartRequest(sessionId, RepoId), connectionId: "c1");
        await sessionManager.GetOrCreateContextAsync(sessionId);
        sessionManager.UpdatePastTokensCount(sessionId, 120);

        time.Advance(TimeSpan.FromMinutes(3));
        await sessionManager.CleanupIdleSessionsAsync();
        Assert.True(store.Contains(sessionId));

        // Simulate LRU eviction from the bounded RAM store occurring between cleanup sweeps.
        var fp = new KvCacheSnapshotFingerprint(RepoId, ContextSize: 8192, KvCacheQuantization: "Q8_0", FlashAttention: true);
        Assert.True(store.TryStore("other-ram-pressure-session", fp, new byte[32], 50, [1]).Succeeded);
        Assert.False(store.Contains(sessionId));

        var ex = await Assert.ThrowsAsync<GatewayOperationException>(
            () => sessionManager.GetOrCreateContextAsync(sessionId));

        Assert.Equal(GatewayErrorCode.SessionNotFound, ex.ErrorCode);
        Assert.Equal(0, modelManager.GetMetrics().ActiveLeases);
        Assert.Equal(0, sessionManager.GetPastTokensCount(sessionId));
    }

    [Fact]
    public async Task HibernatedSnapshotExpiredByTtl_BackgroundCleanupRemovesSessionAndReclaimsRam()
    {
        var (modelManager, _, _) = CreateModelManager(maxContexts: 1);
        var backend = CreateStatefulBackendMock();
        var time = new FakeTimeProvider();
        var store = new InMemoryKvCacheSnapshotStore(
            Options.Create(new KvCacheOffloadSettings { SnapshotTtlMinutes = 5 }),
            time);
        var sessionManager = new SessionInferenceManager(
            modelManager,
            backend.Object,
            NullLogger<SessionInferenceManager>.Instance,
            time,
            idleTimeout: TimeSpan.FromMinutes(2),
            kvCacheSnapshotStore: store);
        _disposables.Add(sessionManager);

        const string sessionId = "s-expired-ram";
        await sessionManager.CreateSessionAsync(new SessionStartRequest(sessionId, RepoId), connectionId: "c1");
        await sessionManager.GetOrCreateContextAsync(sessionId);
        sessionManager.UpdatePastTokensCount(sessionId, 120);

        time.Advance(TimeSpan.FromMinutes(3));
        await sessionManager.CleanupIdleSessionsAsync();
        Assert.True(store.Contains(sessionId));

        // Advancing past the 5m TTL triggers the periodic 1m cleanup timer, evicting both RAM snapshot and session entry.
        time.Advance(TimeSpan.FromMinutes(6));
        await WaitUntilAsync(() => !sessionManager.TryGetSessionRepoId(sessionId, out _));

        Assert.False(store.Contains(sessionId));
        Assert.Equal(0L, store.CurrentTotalBytes);
        Assert.Equal(0, modelManager.GetMetrics().ActiveLeases);
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => sessionManager.GetOrCreateContextAsync(sessionId));
    }

    [Fact]
    public async Task ExplicitReleaseSession_PurgesRamSnapshot_SoSubsequentJoinStartsFresh()
    {
        var (modelManager, _, _) = CreateModelManager(maxContexts: 1);
        var backend = CreateStatefulBackendMock();
        var time = new FakeTimeProvider();
        var store = new InMemoryKvCacheSnapshotStore(Options.Create(new KvCacheOffloadSettings()), time);
        var sessionManager = new SessionInferenceManager(
            modelManager,
            backend.Object,
            NullLogger<SessionInferenceManager>.Instance,
            time,
            idleTimeout: TimeSpan.FromMinutes(2),
            kvCacheSnapshotStore: store);
        _disposables.Add(sessionManager);

        const string sessionId = "s-explicit-close";
        await sessionManager.CreateSessionAsync(new SessionStartRequest(sessionId, RepoId), connectionId: "c1");
        await sessionManager.GetOrCreateContextAsync(sessionId);
        sessionManager.UpdatePastTokensCount(sessionId, 200);

        time.Advance(TimeSpan.FromMinutes(3));
        await sessionManager.CleanupIdleSessionsAsync();
        Assert.True(store.Contains(sessionId));

        // Explicit LeaveSession / DestroySession must wipe the RAM snapshot too.
        await sessionManager.ReleaseSessionAsync(sessionId, destroySlot: true);
        Assert.False(store.Contains(sessionId));

        await sessionManager.CreateSessionAsync(new SessionStartRequest(sessionId, RepoId), connectionId: "c2");
        Assert.Equal(0, sessionManager.GetPastTokensCount(sessionId));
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