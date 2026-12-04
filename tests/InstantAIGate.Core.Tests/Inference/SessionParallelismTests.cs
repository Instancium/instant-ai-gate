namespace InstantAIGate.Core.Tests.Inference;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Interfaces.Inference;
using InstantAIGate.Core.Interfaces.Native;
using InstantAIGate.Core.Services.Inference;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

/// <summary>
/// Structural parallelism proofs for the session → context-pool chain (no native model).
/// WHY STRUCTURAL INSTEAD OF TIMING: a wall-clock speedup assertion flakes on loaded machines.
/// These tests assert the mechanism that produces parallelism — per-session execution gates and
/// per-session context leases — so a regression to a global lock or a shared context fails
/// deterministically regardless of hardware speed. The 2-second waits are deadlock detectors,
/// not speed heuristics.
/// </summary>
public sealed class SessionParallelismTests : IDisposable
{
    private const string RepoId = "parallel-model";
    private static readonly TimeSpan DeadlockGuard = TimeSpan.FromSeconds(2);
    private readonly List<IDisposable> _disposables = [];

    [Fact]
    public async Task ExecutionGates_DifferentSessions_AreHeldSimultaneously_SameSessionStillExcluded()
    {
        var sessionManager = new SessionInferenceManager(
            new Mock<IModelManager>().Object,
            new Mock<IBackendFacade>().Object,
            NullLogger<SessionInferenceManager>.Instance,
            new FakeTimeProvider(),
            idleTimeout: TimeSpan.FromMinutes(10));
        _disposables.Add(sessionManager);

        await sessionManager.CreateSessionAsync(new SessionStartRequest("parallel-a", RepoId));
        await sessionManager.CreateSessionAsync(new SessionStartRequest("parallel-b", RepoId));

        // Two DIFFERENT sessions must hold their execution gates at the same time.
        // A global (model-wide or manager-wide) gate deadlocks here and fails on the guard.
        using IDisposable gateA = await sessionManager
            .AcquireSessionExecutionGateAsync("parallel-a")
            .WaitAsync(DeadlockGuard);
        using IDisposable gateB = await sessionManager
            .AcquireSessionExecutionGateAsync("parallel-b")
            .WaitAsync(DeadlockGuard);

        // The SAME session must still be serialized: the per-session invariant is preserved.
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sessionManager.AcquireSessionExecutionGateAsync("parallel-a", cts.Token));
    }

    [Fact]
    public async Task GetOrCreateContext_TwoSessions_LeaseDistinctContexts_ThirdWaitsUntilRelease()
    {
        ModelManager modelManager = CreateModelManagerWithStubContexts();
        await modelManager.LoadModelAsync(new ModelSettings
        {
            RepoId = RepoId,
            MaxContexts = 2,
            Type = ModelType.Llm
        });

        var sessionManager = new SessionInferenceManager(
            modelManager,
            new Mock<IBackendFacade>().Object,
            NullLogger<SessionInferenceManager>.Instance,
            new FakeTimeProvider(),
            idleTimeout: TimeSpan.FromMinutes(10));
        _disposables.Add(sessionManager);

        await sessionManager.CreateSessionAsync(new SessionStartRequest("ctx-a", RepoId));
        await sessionManager.CreateSessionAsync(new SessionStartRequest("ctx-b", RepoId));
        await sessionManager.CreateSessionAsync(new SessionStartRequest("ctx-c", RepoId));

        InferenceContext ctxA = await sessionManager.GetOrCreateContextAsync("ctx-a").WaitAsync(DeadlockGuard);
        InferenceContext ctxB = await sessionManager.GetOrCreateContextAsync("ctx-b").WaitAsync(DeadlockGuard);

        // Per-session contexts, not one shared context recycled between sessions.
        Assert.NotSame(ctxA.TextContext.Handle, ctxB.TextContext.Handle);
        Assert.Equal(2, modelManager.GetMetrics().ActiveLeases);

        // The ceiling is visible: with MaxContexts=2 the third session waits instead of
        // silently sharing a context or evicting a live one.
        using var exhaustedCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sessionManager.GetOrCreateContextAsync("ctx-c", exhaustedCts.Token));

        // Releasing one session frees exactly one slot for the waiter.
        await sessionManager.ReleaseSessionAsync("ctx-a");
        InferenceContext ctxC = await sessionManager.GetOrCreateContextAsync("ctx-c").WaitAsync(DeadlockGuard);
        Assert.NotNull(ctxC);
        Assert.Equal(2, modelManager.GetMetrics().ActiveLeases);
    }

    private ModelManager CreateModelManagerWithStubContexts()
    {
        var provider = new Mock<IModelProvider>();
        var locator = new Mock<IModelLocator>();
        var queue = new Mock<IQueueManager>();

        locator
            .Setup(l => l.ResolvePathsAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedModelPaths("/fake/parallel.gguf", null, 1024));
        provider
            .Setup(p => p.InitializeAsync(It.IsAny<ModelSettings>(), It.IsAny<ResolvedModelPaths>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        provider
            .Setup(p => p.GetInferenceContextAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var handle = new Mock<IContextHandle>().Object;
                var textCtx = new ModelContext(handle, (_, _) => { });
                return new InferenceContext(textCtx, null);
            });

        var manager = new ModelManager(
            provider.Object,
            locator.Object,
            queue.Object,
            NullLogger<ModelManager>.Instance);
        _disposables.Add(manager);
        return manager;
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