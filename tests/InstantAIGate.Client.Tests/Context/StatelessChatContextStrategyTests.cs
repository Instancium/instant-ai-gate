namespace InstantAIGate.Client.Tests.Context;

using System;
using System.Linq;
using System.Threading.Tasks;
using InstantAIGate.Client.Context;

/// <summary>
/// Seam-based unit tests for the zero-retention KV-cache strategy (TZ D3 DoD):
/// every turn joins a fresh session and hard-destroys it on seal, disposal performs no RPCs.
/// </summary>
public sealed class StatelessChatContextStrategyTests
{
    private const string SessionId = "stateless-session";
    private const string RepoId = "stateless-model";

    private static (StatelessChatContextStrategy Strategy, FakeGatewaySessionCommands Commands) Create()
    {
        var commands = new FakeGatewaySessionCommands();
        return (new StatelessChatContextStrategy(_ => commands), commands);
    }

    [Fact]
    public async Task PrepareTurn_JoinsOnEveryTurn()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);

        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.PrepareTurnAsync(scope, ct);

        Assert.Equal(2, commands.Calls.Count(c => c.StartsWith("Join:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task SealTurn_DestroysOnEveryTurn()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);

        await strategy.SealTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        Assert.Equal(2, commands.Calls.Count(c => c.StartsWith("Destroy:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task CloseAsync_PerformsNoLifecycleRpcs()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);

        await strategy.CloseAsync(scope, ct);

        Assert.Empty(commands.Calls);
    }

    [Fact]
    public async Task PrepareTurn_NullScope_ThrowsArgumentNullException()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, _) = Create();

        await Assert.ThrowsAsync<ArgumentNullException>(() => strategy.PrepareTurnAsync(null!, ct));
    }
}
