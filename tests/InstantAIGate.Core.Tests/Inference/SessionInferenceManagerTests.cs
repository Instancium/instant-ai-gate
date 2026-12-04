namespace InstantAIGate.Core.Tests.Inference;

using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Interfaces.Inference;
using InstantAIGate.Core.Services.Inference;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

public class SessionInferenceManagerTests : IDisposable
{
    private readonly Mock<IModelManager> _mockModelManager;
    private readonly Mock<IBackendFacade> _mockBackendFacade;
    private readonly FakeTimeProvider _timeProvider;
    private readonly SessionInferenceManager _sessionManager;

    public SessionInferenceManagerTests()
    {
        _mockModelManager = new Mock<IModelManager>();
        _mockBackendFacade = new Mock<IBackendFacade>();
        _timeProvider = new FakeTimeProvider();
        _sessionManager = new SessionInferenceManager(
            _mockModelManager.Object,
            _mockBackendFacade.Object,
            NullLogger<SessionInferenceManager>.Instance,
            _timeProvider,
            idleTimeout: TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task CreateSession_RegistersActiveSession()
    {
        var request = new SessionStartRequest("session-1", "test-repo");
        await _sessionManager.CreateSessionAsync(request);
        Assert.True(_sessionManager.TryGetSessionRepoId("session-1", out var repoId));
        Assert.Equal("test-repo", repoId);
    }

    [Fact]
    public async Task CreateSession_DuplicateSessionId_ResumesWithoutException()
    {
        var request = new SessionStartRequest("session-1", "test-repo");
        await _sessionManager.CreateSessionAsync(request);
        var exception = await Record.ExceptionAsync(() => _sessionManager.CreateSessionAsync(request));
        Assert.Null(exception);
    }

    [Fact]
    public async Task ReleaseSession_DisposesContextAndFreesSession()
    {
        var request = new SessionStartRequest("session-1", "test-repo");
        await _sessionManager.CreateSessionAsync(request);
        await _sessionManager.ReleaseSessionAsync("session-1");
        Assert.False(_sessionManager.TryGetSessionRepoId("session-1", out _));
    }

    [Fact]
    public async Task IdleTimeout_AutomaticallyReleasesContextAndEvictsSession()
    {
        var request = new SessionStartRequest("session-auto-evict", "test-repo");
        await _sessionManager.CreateSessionAsync(request);
        Assert.True(_sessionManager.TryGetSessionRepoId("session-auto-evict", out _));
        _timeProvider.Advance(TimeSpan.FromMinutes(6));
        await _sessionManager.CleanupIdleSessionsAsync();
        Assert.False(_sessionManager.TryGetSessionRepoId("session-auto-evict", out _));
    }

    [Fact]
    public async Task ConcurrencyGuard_PreventsParallelDeltaGenerationOnSameSession()
    {
        var request = new SessionStartRequest("session-lock", "test-repo");
        await _sessionManager.CreateSessionAsync(request);
        using var sessionGate = await _sessionManager.AcquireSessionExecutionGateAsync("session-lock");
        Assert.NotNull(sessionGate);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await _sessionManager.AcquireSessionExecutionGateAsync("session-lock", cts.Token);
        });
    }

    [Fact]
    public async Task CancelActiveGeneration_WhileExecutionGateHeld_SignalsTurnScopeWithoutDeadlockAndPreservesSession()
    {
        const string sessionId = "session-cancel-live";
        await _sessionManager.CreateSessionAsync(new SessionStartRequest(sessionId, "test-repo"));
        _sessionManager.UpdatePastTokensCount(sessionId, 42);
        _sessionManager.AppendSessionTokens(sessionId, [10, 20, 30]);

        using var executionGate = await _sessionManager.AcquireSessionExecutionGateAsync(sessionId);
        using var externalCts = new CancellationTokenSource();
        using var turnScope = _sessionManager.BeginTurnCancellation(sessionId, externalCts.Token);

        Assert.False(turnScope.Token.IsCancellationRequested);
        Assert.False(turnScope.IsTurnCancellationRequested);

        bool signaled = _sessionManager.CancelActiveGeneration(sessionId);

        Assert.True(signaled);
        Assert.True(turnScope.IsTurnCancellationRequested);
        Assert.True(turnScope.Token.IsCancellationRequested);
        Assert.False(externalCts.IsCancellationRequested);

        Assert.True(_sessionManager.TryGetSessionRepoId(sessionId, out var repoId));
        Assert.Equal("test-repo", repoId);
        Assert.Equal(42, _sessionManager.GetPastTokensCount(sessionId));
        Assert.Equal(new[] { 10, 20, 30 }, _sessionManager.GetSessionPrefixTokens(sessionId));
    }

    [Fact]
    public async Task BeginTurnCancellation_ExternalTokenCancelled_CancelsCombinedTokenWithoutClientFlag()
    {
        const string sessionId = "session-cancel-external";
        await _sessionManager.CreateSessionAsync(new SessionStartRequest(sessionId, "test-repo"));

        using var externalCts = new CancellationTokenSource();
        using var turnScope = _sessionManager.BeginTurnCancellation(sessionId, externalCts.Token);

        externalCts.Cancel();

        Assert.True(turnScope.Token.IsCancellationRequested);
        Assert.False(turnScope.IsTurnCancellationRequested);
    }

    [Fact]
    public async Task CancelActiveGeneration_WhenNoActiveTurnOrUnknownSession_ReturnsFalse()
    {
        const string sessionId = "session-cancel-idle";
        await _sessionManager.CreateSessionAsync(new SessionStartRequest(sessionId, "test-repo"));

        Assert.False(_sessionManager.CancelActiveGeneration("missing-session"));
        Assert.False(_sessionManager.CancelActiveGeneration(sessionId));

        var scope = _sessionManager.BeginTurnCancellation(sessionId);
        scope.Dispose();

        Assert.False(_sessionManager.CancelActiveGeneration(sessionId));
    }

    [Fact]
    public void BeginTurnCancellation_UnknownSession_ThrowsKeyNotFoundException()
    {
        Assert.Throws<KeyNotFoundException>(() => _sessionManager.BeginTurnCancellation("nonexistent-session"));
    }

    public void Dispose()
    {
        _sessionManager.Dispose();
    }
}
