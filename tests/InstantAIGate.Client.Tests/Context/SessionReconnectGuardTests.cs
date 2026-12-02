namespace InstantAIGate.Client.Tests.Context;

using System;
using System.Linq;
using System.Threading.Tasks;
using InstantAIGate.Client.Context;

/// <summary>
/// Unit tests for the shared reconnect/verification guard (TZ D1 DoD):
/// connection change triggers re-join, token loss raises GatewaySessionLostException,
/// and a repeated call on an unchanged connection performs no additional RPCs.
/// </summary>
public sealed class SessionReconnectGuardTests
{
    private const string SessionId = "test-session";
    private const string RepoId = "test-model";

    [Fact]
    public async Task EnsureJoined_FirstCall_JoinsOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var commands = new FakeGatewaySessionCommands();
        var guard = new SessionReconnectGuard();

        await guard.EnsureJoinedAsync(commands, SessionId, RepoId, null, ct);

        Assert.True(guard.IsJoined);
        Assert.False(guard.IsFaulted);
        Assert.Single(commands.Calls);
        Assert.StartsWith("Join:", commands.Calls[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnsureJoined_SameConnection_PerformsNoAdditionalRpcs()
    {
        var ct = TestContext.Current.CancellationToken;
        var commands = new FakeGatewaySessionCommands { TokenCount = 50 };
        var guard = new SessionReconnectGuard();
        await guard.EnsureJoinedAsync(commands, SessionId, RepoId, null, ct);

        await guard.EnsureJoinedAsync(commands, SessionId, RepoId, 50, ct);

        Assert.Single(commands.Calls);
    }

    [Fact]
    public async Task EnsureJoined_ConnectionChanged_RejoinsSession()
    {
        var ct = TestContext.Current.CancellationToken;
        var commands = new FakeGatewaySessionCommands();
        var guard = new SessionReconnectGuard();
        await guard.EnsureJoinedAsync(commands, SessionId, RepoId, null, ct);

        commands.ConnectionId = "connection-2";
        await guard.EnsureJoinedAsync(commands, SessionId, RepoId, null, ct);

        Assert.Equal(2, commands.Calls.Count(c => c.StartsWith("Join:", StringComparison.Ordinal)));
        Assert.True(guard.IsJoined);
    }

    [Fact]
    public async Task EnsureJoined_ConnectionChanged_TokensBelowExpected_ThrowsAndLatchesFault()
    {
        var ct = TestContext.Current.CancellationToken;
        var commands = new FakeGatewaySessionCommands();
        var guard = new SessionReconnectGuard();
        await guard.EnsureJoinedAsync(commands, SessionId, RepoId, null, ct);

        commands.ConnectionId = "connection-2";
        commands.TokenCount = 40;

        var ex = await Assert.ThrowsAsync<GatewaySessionLostException>(
            () => guard.EnsureJoinedAsync(commands, SessionId, RepoId, 100, ct));
        Assert.Equal(SessionId, ex.SessionId);
        Assert.True(guard.IsFaulted);

        await Assert.ThrowsAsync<GatewaySessionLostException>(
            () => guard.EnsureJoinedAsync(commands, SessionId, RepoId, null, ct));
    }

    [Fact]
    public async Task EnsureJoined_ConnectionChanged_TokensSufficient_Succeeds()
    {
        var ct = TestContext.Current.CancellationToken;
        var commands = new FakeGatewaySessionCommands();
        var guard = new SessionReconnectGuard();
        await guard.EnsureJoinedAsync(commands, SessionId, RepoId, null, ct);

        commands.ConnectionId = "connection-2";
        commands.TokenCount = 120;
        await guard.EnsureJoinedAsync(commands, SessionId, RepoId, 100, ct);

        Assert.False(guard.IsFaulted);
        Assert.Equal(2, commands.Calls.Count(c => c.StartsWith("Join:", StringComparison.Ordinal)));
        Assert.Single(commands.Calls, c => c.StartsWith("Count:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnsureJoined_VerificationReadFails_ThrowsWithInnerExceptionAndLatches()
    {
        var ct = TestContext.Current.CancellationToken;
        var commands = new FakeGatewaySessionCommands();
        var guard = new SessionReconnectGuard();
        await guard.EnsureJoinedAsync(commands, SessionId, RepoId, null, ct);

        commands.ConnectionId = "connection-2";
        var inner = new InvalidOperationException("count read failed");
        commands.GetTokenCountError = inner;

        var ex = await Assert.ThrowsAsync<GatewaySessionLostException>(
            () => guard.EnsureJoinedAsync(commands, SessionId, RepoId, 100, ct));
        Assert.Same(inner, ex.InnerException);
        Assert.True(guard.IsFaulted);
    }

    [Fact]
    public async Task Fault_LatchesUntilReset_ThenJoinsAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var commands = new FakeGatewaySessionCommands();
        var guard = new SessionReconnectGuard();
        await guard.EnsureJoinedAsync(commands, SessionId, RepoId, null, ct);

        guard.Fault();
        Assert.True(guard.IsFaulted);
        await Assert.ThrowsAsync<GatewaySessionLostException>(
            () => guard.EnsureJoinedAsync(commands, SessionId, RepoId, null, ct));

        guard.Reset();
        Assert.False(guard.IsFaulted);
        Assert.False(guard.IsJoined);

        await guard.EnsureJoinedAsync(commands, SessionId, RepoId, null, ct);
        Assert.Equal(2, commands.Calls.Count(c => c.StartsWith("Join:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task EnsureJoined_NullCommands_ThrowsArgumentNullException()
    {
        var ct = TestContext.Current.CancellationToken;
        var guard = new SessionReconnectGuard();

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => guard.EnsureJoinedAsync(null!, SessionId, RepoId, null, ct));
    }
}