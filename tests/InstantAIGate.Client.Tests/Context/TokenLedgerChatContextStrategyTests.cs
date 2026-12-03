namespace InstantAIGate.Client.Tests.Context;

using System;
using System.Linq;
using System.Threading.Tasks;
using InstantAIGate.Client.Context;
using InstantAIGate.Core.Dtos.Inference;

/// <summary>
/// Seam-based unit tests for the token ledger strategy (TZ C1 foundation): contiguous verified
/// spans, prefix pinning, strict loss detection, reconnect verification, full turn transcript
/// capture required by compaction, ledger invalidation hooks, and the absence of a pointless
/// verification read on first join.
/// </summary>
public sealed class TokenLedgerChatContextStrategyTests
{
    private const string SessionId = "ledger-session";
    private const string RepoId = "ledger-model";

    private static (TokenLedgerChatContextStrategy Strategy, FakeGatewaySessionCommands Commands) Create()
    {
        var commands = new FakeGatewaySessionCommands();
        return (new TokenLedgerChatContextStrategy(_ => commands), commands);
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
    public async Task PrepareTurn_FirstJoin_PerformsNoVerificationRead()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);

        await strategy.PrepareTurnAsync(scope, ct);

        Assert.Single(commands.Calls);
        Assert.DoesNotContain(commands.Calls, c => c.StartsWith("Count:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SealTurn_RecordsContiguousSpansAndPinsPrefix()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);

        commands.TokenCount = 40;
        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        commands.TokenCount = 90;
        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        Assert.Equal(2, strategy.TurnSpans.Count);
        Assert.Equal(new SessionTurnTokenSpan(0, 0, 40), strategy.TurnSpans[0]);
        Assert.Equal(new SessionTurnTokenSpan(1, 40, 90), strategy.TurnSpans[1]);
        Assert.Equal(90, strategy.PastTokens);
        Assert.Equal(40, strategy.PrefixEndPos);
        Assert.Equal(2, commands.Calls.Count(c => c.StartsWith("Count:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task SealTurn_CapturesBothSidesOfTurnForCompaction()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);
        var observer = (IChatTurnObserver)strategy;
        var prefixMessage = new ChatMessage("system", "prefix");
        var turnMessage = new ChatMessage("user", "question");

        commands.TokenCount = 40;
        observer.OnTurnStarting(prefixMessage);
        observer.OnTurnCompleted("prefix acknowledged");
        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        commands.TokenCount = 90;
        observer.OnTurnStarting(turnMessage);
        observer.OnTurnCompleted("answer text");
        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        Assert.Equal(2, strategy.TurnMessages.Count);
        Assert.Same(prefixMessage, strategy.TurnMessages[0]);
        Assert.Same(turnMessage, strategy.TurnMessages[1]);
        Assert.Equal(2, strategy.TurnResponses.Count);
        Assert.Equal("prefix acknowledged", strategy.TurnResponses[0]);
        Assert.Equal("answer text", strategy.TurnResponses[1]);
    }

    [Fact]
    public async Task SealTurn_WithoutCompletionNotification_RecordsNullResponse()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);

        commands.TokenCount = 40;
        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        Assert.Single(strategy.TurnMessages);
        Assert.Null(strategy.TurnMessages[0]);
        Assert.Single(strategy.TurnResponses);
        Assert.Null(strategy.TurnResponses[0]);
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
        await strategy.PrepareTurnAsync(scope, ct);
        await Assert.ThrowsAsync<GatewaySessionLostException>(() => strategy.SealTurnAsync(scope, ct));
        await Assert.ThrowsAsync<GatewaySessionLostException>(() => strategy.PrepareTurnAsync(scope, ct));
    }

    [Fact]
    public async Task PrepareTurn_AfterReconnect_BelowLedgerBaseline_Throws()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);

        commands.TokenCount = 40;
        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        commands.ConnectionId = "connection-2";
        commands.TokenCount = 10;

        await Assert.ThrowsAsync<GatewaySessionLostException>(() => strategy.PrepareTurnAsync(scope, ct));
    }

    [Fact]
    public async Task CloseAsync_LeavesSessionAndClearsLedger()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);

        commands.TokenCount = 40;
        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        await strategy.CloseAsync(scope, ct);

        Assert.Single(commands.Calls, c => c.StartsWith("Leave:", StringComparison.Ordinal));
        Assert.Empty(strategy.TurnSpans);
        Assert.Empty(strategy.TurnMessages);
        Assert.Empty(strategy.TurnResponses);
        Assert.Equal(0, strategy.PastTokens);
        Assert.Null(strategy.PrefixEndPos);
    }

    [Fact]
    public async Task InvalidateTurns_ClearsTranscriptButKeepsPrefix()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);
        var observer = (IChatTurnObserver)strategy;

        commands.TokenCount = 40;
        observer.OnTurnStarting(new ChatMessage("system", "prefix"));
        observer.OnTurnCompleted("ok");
        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        commands.TokenCount = 90;
        observer.OnTurnStarting(new ChatMessage("user", "question"));
        observer.OnTurnCompleted("answer");
        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        strategy.InvalidateTurns(55);

        Assert.Empty(strategy.TurnSpans);
        Assert.Empty(strategy.TurnMessages);
        Assert.Empty(strategy.TurnResponses);
        Assert.Equal(55, strategy.PastTokens);
        Assert.Equal(40, strategy.PrefixEndPos);
    }

    [Fact]
    public async Task InvalidateAll_ClearsPrefixAndForcesRejoin()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);

        commands.TokenCount = 40;
        await strategy.PrepareTurnAsync(scope, ct);
        await strategy.SealTurnAsync(scope, ct);

        strategy.InvalidateAll(0);

        Assert.Empty(strategy.TurnSpans);
        Assert.Equal(0, strategy.PastTokens);
        Assert.Null(strategy.PrefixEndPos);

        // WHY REJOIN: the session was destroyed server-side, so the remembered connection identity
        // must not suppress the next join.
        await strategy.PrepareTurnAsync(scope, ct);
        Assert.Equal(2, commands.Calls.Count(c => c.StartsWith("Join:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task SealTurn_WithoutPreparedTurn_PerformsNoRpcs()
    {
        var ct = TestContext.Current.CancellationToken;
        var (strategy, commands) = Create();
        var scope = new TestChatSessionScope(SessionId, RepoId);

        await strategy.SealTurnAsync(scope, ct);

        Assert.Empty(commands.Calls);
        Assert.Empty(strategy.TurnSpans);
    }
}
