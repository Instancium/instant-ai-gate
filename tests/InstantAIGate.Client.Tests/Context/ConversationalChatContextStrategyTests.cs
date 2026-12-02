namespace InstantAIGate.Client.Tests.Context;

using System;
using System.Linq;
using System.Threading.Tasks;
using InstantAIGate.Client.Context;

/// <summary>
/// Seam-based unit tests for the conversational KV-cache strategy (TZ D1/D3 DoD):
/// single join per client scope, monotonic token baseline on seal, strict loss detection,
/// and reconnect verification without any network involvement.
/// </summary>
public sealed class ConversationalChatContextStrategyTests
{
    private const string SessionId = "conv-session";
    private const string RepoId = "conv-model";

    private static (ConversationalChatContextStrategy Strategy, FakeGatewaySessionCommands Commands) Create()
    {
        var commands = new FakeGatewaySessionCommands();
        return (new ConversationalChatContextStrategy(_ => commands), commands);
    }

    [Fact]
    public async Task PrepareTurn_JoinsOnceAcrossTurns()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);

        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.PrepareTurnAsync(scope, ct);

        Assert.Single(commands.Calls, c => c.StartsWith("Join:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SealTurn_RecordsBaselineAndAcceptsGrowth()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);
        commands.TokenCount = 40;

        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        commands.TokenCount = 90;
        await strategy.SealTurnAsync(scope, ct);

        Assert.Equal(2, commands.Calls.Count(c => c.StartsWith("Count:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task SealTurn_TokenLossBelowBaseline_ThrowsAndLatchesStrategy()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);
        commands.TokenCount = 40;
        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        commands.TokenCount = 10;
        await Assert.ThrowsAsync<GatewaySessionLostException>(() => strategy.SealTurnAsync(scope, ct));

        await Assert.ThrowsAsync<GatewaySessionLostException>(() => strategy.PrepareTurnAsync(scope, ct));
    }

    [Fact]
    public async Task PrepareTurn_AfterReconnect_VerifiesRetainedBaseline()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);
        commands.TokenCount = 40;
        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        commands.ConnectionId = "connection-2";
        await strategy.PrepareTurnAsync(scope, ct);
        Assert.Equal(2, commands.Calls.Count(c => c.StartsWith("Join:", StringComparison.Ordinal)));

        commands.ConnectionId = "connection-3";
        commands.TokenCount = 15;
        await Assert.ThrowsAsync<GatewaySessionLostException>(() => strategy.PrepareTurnAsync(scope, ct));
    }

    [Fact]
    public async Task CloseAsync_LeavesSessionOnceAndNoOpsWhenNeverJoined()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);

        await strategy.CloseAsync(scope, ct);
        Assert.Empty(commands.Calls);

        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.CloseAsync(scope, ct);
        await strategy.CloseAsync(scope, ct);

        Assert.Single(commands.Calls, c => c.StartsWith("Leave:", StringComparison.Ordinal));
    }
}
