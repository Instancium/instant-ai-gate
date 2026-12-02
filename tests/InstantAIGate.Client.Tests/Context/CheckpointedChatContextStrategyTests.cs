namespace InstantAIGate.Client.Tests.Context;

using System;
using System.Linq;
using System.Threading.Tasks;
using InstantAIGate.Client.Context;

/// <summary>
/// Seam-based unit tests for the checkpointed KV-cache strategy (TZ D1/D3 DoD):
/// warm-up pinning, exact-equality rollback verification, fault latching on mismatch,
/// reconnect verification against the pinned checkpoint, and destroy-on-close.
/// </summary>
public sealed class CheckpointedChatContextStrategyTests
{
    private const string SessionId = "checkpoint-session";
    private const string RepoId = "checkpoint-model";

    private static (CheckpointedChatContextStrategy Strategy, FakeGatewaySessionCommands Commands) Create()
    {
        var commands = new FakeGatewaySessionCommands();
        return (new CheckpointedChatContextStrategy(_ => commands), commands);
    }

    [Fact]
    public async Task SealTurn_WarmupPinsPositiveTokenCount()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);
        commands.TokenCount = 120;

        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        Assert.Equal(120, strategy.CheckpointPosition);
    }

    [Fact]
    public async Task SealTurn_WarmupWithZeroTokens_ThrowsAndLatchesStrategy()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);
        commands.TokenCount = 0;

        await strategy.PrepareTurnAsync(scope, ct);
        await Assert.ThrowsAsync<GatewaySessionLostException>(() => strategy.SealTurnAsync(scope, ct));
        await Assert.ThrowsAsync<GatewaySessionLostException>(() => strategy.PrepareTurnAsync(scope, ct));
    }

    [Fact]
    public async Task SealTurn_CheckpointedTurn_RollsBackToPinnedPosition()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);
        commands.TokenCount = 120;
        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        commands.TokenCount = 200;
        await strategy.SealTurnAsync(scope, ct);

        Assert.Single(commands.Calls, c => c.StartsWith("Rollback:" + SessionId + ":120", StringComparison.Ordinal));
        Assert.Equal(120, commands.TokenCount);
    }

    [Fact]
    public async Task SealTurn_RollbackCountMismatch_ThrowsAndLatchesStrategy()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);
        commands.TokenCount = 120;
        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        commands.TruncateOnRollback = false;
        commands.TokenCount = 999;
        await Assert.ThrowsAsync<GatewaySessionLostException>(() => strategy.SealTurnAsync(scope, ct));
        await Assert.ThrowsAsync<GatewaySessionLostException>(() => strategy.PrepareTurnAsync(scope, ct));
    }

    [Fact]
    public async Task PrepareTurn_AfterReconnect_BelowCheckpoint_Throws()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);
        commands.TokenCount = 120;
        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        commands.ConnectionId = "connection-2";
        commands.TokenCount = 60;
        await Assert.ThrowsAsync<GatewaySessionLostException>(() => strategy.PrepareTurnAsync(scope, ct));
    }

    [Fact]
    public async Task CloseAsync_DestroysSessionAndResetsCheckpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);
        commands.TokenCount = 120;
        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        await strategy.CloseAsync(scope, ct);

        Assert.Single(commands.Calls, c => c.StartsWith("Destroy:", StringComparison.Ordinal));
        Assert.Null(strategy.CheckpointPosition);
    }

    [Fact]
    public async Task CaptureCheckpointAsync_PinsExplicitTokenCount()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);
        commands.TokenCount = 77;

        int captured = await strategy.CaptureCheckpointAsync(scope, ct);

        Assert.Equal(77, captured);
        Assert.Equal(77, strategy.CheckpointPosition);
    }
}
