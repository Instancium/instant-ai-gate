namespace InstantAIGate.Core.Tests.Session;

using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Interfaces.Inference;
using InstantAIGate.Core.Services.Inference;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using System;
using System.Threading.Tasks;
using Xunit;

public sealed class SessionReleaseSafetyTests : IDisposable
{
    private readonly Mock<IModelManager> _mockModelManager;
    private readonly Mock<IBackendFacade> _mockBackendFacade;
    private readonly FakeTimeProvider _timeProvider;
    private readonly SessionInferenceManager _sessionManager;

    public SessionReleaseSafetyTests()
    {
        _mockModelManager = new Mock<IModelManager>();
        _mockBackendFacade = new Mock<IBackendFacade>();
        _timeProvider = new FakeTimeProvider();
        _sessionManager = new SessionInferenceManager(
            _mockModelManager.Object,
            _mockBackendFacade.Object,
            NullLogger<SessionInferenceManager>.Instance,
            _timeProvider,
            idleTimeout: TimeSpan.FromMinutes(10));
    }

    [Fact]
    public async Task ReleaseSession_WaitsForExecutionGate_BeforeCompleting()
    {
        var request = new SessionStartRequest("session-gate", "test-repo");
        await _sessionManager.CreateSessionAsync(request);
        var gate = await _sessionManager.AcquireSessionExecutionGateAsync("session-gate");
        var releaseTask = _sessionManager.ReleaseSessionAsync("session-gate", destroySlot: false);
        await Task.Delay(100);
        Assert.False(releaseTask.IsCompleted);
        gate.Dispose();
        await releaseTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(releaseTask.IsCompleted);
    }

    [Fact]
    public async Task ReleaseSession_WhenSessionDoesNotExist_CompletesGracefully()
    {
        var exception = await Record.ExceptionAsync(
            () => _sessionManager.ReleaseSessionAsync("nonexistent-session"));
        Assert.Null(exception);
    }

    [Fact]
    public async Task IdleCleanup_OnlyEvictsSessionsBeyondTimeout()
    {
        var request = new SessionStartRequest("session-idle-test", "test-repo");
        await _sessionManager.CreateSessionAsync(request);
        _timeProvider.Advance(TimeSpan.FromMinutes(11));
        await _sessionManager.CleanupIdleSessionsAsync();
        Assert.False(_sessionManager.TryGetSessionRepoId("session-idle-test", out _));
    }

    [Fact]
    public async Task IdleCleanup_DoesNotEvictRecentlyTouchedSessions()
    {
        var request = new SessionStartRequest("session-active", "test-repo");
        await _sessionManager.CreateSessionAsync(request);
        _timeProvider.Advance(TimeSpan.FromMinutes(9));
        _sessionManager.UpdatePastTokensCount("session-active", 50);
        _timeProvider.Advance(TimeSpan.FromMinutes(5));
        await _sessionManager.CleanupIdleSessionsAsync();
        Assert.True(_sessionManager.TryGetSessionRepoId("session-active", out _));
    }

    [Fact]
    public async Task IdleCleanup_DoesNotEvictActivelyGeneratingSession()
    {
        var request = new SessionStartRequest("session-generating", "test-repo");
        await _sessionManager.CreateSessionAsync(request);
        using var executionGate = await _sessionManager.AcquireSessionExecutionGateAsync("session-generating");
        _timeProvider.Advance(TimeSpan.FromMinutes(15));
        await _sessionManager.CleanupIdleSessionsAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(_sessionManager.TryGetSessionRepoId("session-generating", out _));
    }

    [Fact]
    public async Task IdleCleanup_DoesNotEvictSessionWithActiveTurnScope_AndEvictsOnceTurnEnds()
    {
        const string sessionId = "session-active-turn";
        await _sessionManager.CreateSessionAsync(new SessionStartRequest(sessionId, "test-repo"));

        using (var executionGate = await _sessionManager.AcquireSessionExecutionGateAsync(sessionId))
        using (var turnScope = _sessionManager.BeginTurnCancellation(sessionId))
        {
            _timeProvider.Advance(TimeSpan.FromMinutes(15));
            await _sessionManager.CleanupIdleSessionsAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(_sessionManager.TryGetSessionRepoId(sessionId, out _));
        }

        _timeProvider.Advance(TimeSpan.FromMinutes(11));
        await _sessionManager.CleanupIdleSessionsAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(_sessionManager.TryGetSessionRepoId(sessionId, out _));
    }

    public void Dispose()
    {
        _sessionManager.Dispose();
    }
}
