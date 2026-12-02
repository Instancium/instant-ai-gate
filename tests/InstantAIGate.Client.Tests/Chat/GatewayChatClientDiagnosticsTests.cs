namespace InstantAIGate.Client.Tests.Chat;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using InstantAIGate.Client.Chat;
using InstantAIGate.Client.Context;
using InstantAIGate.Client.Tests.Transport;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;

/// <summary>
/// Contract tests for the per-turn diagnostics surface (TZ C4): the detailed delta stream exposes
/// IsDone and FinishReason previously dropped by IChatClient, and CompleteDetailedAsync reports the
/// server-side cached token count observed after the turn sealed.
/// </summary>
public sealed class GatewayChatClientDiagnosticsTests
{
    [Fact]
    public async Task StreamDetailedAsync_YieldsContentDeltasAndTerminalMarkerWithFinishReason()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "al"));
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "pha"));
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, string.Empty, true, "stop"));
        };

        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);

        var deltas = new List<ChatTokenDelta>();
        await foreach (ChatTokenDelta delta in client.StreamDetailedAsync(new ChatMessage("user", "prompt"), ct))
        {
            deltas.Add(delta);
        }

        Assert.Equal(3, deltas.Count);
        Assert.Equal("al", deltas[0].Content);
        Assert.False(deltas[0].IsDone);
        Assert.Null(deltas[0].FinishReason);
        Assert.Equal("pha", deltas[1].Content);
        Assert.False(deltas[1].IsDone);
        Assert.Equal(string.Empty, deltas[2].Content);
        Assert.True(deltas[2].IsDone);
        Assert.Equal("stop", deltas[2].FinishReason);
    }

    [Fact]
    public async Task CompleteDetailedAsync_AggregatesTextFinishReasonAndPastTokens()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "Hello"));
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, " world"));
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, string.Empty, true, "stop"));
        };

        // WHY CONVERSATIONAL: the stateless policy destroys the session on seal, which zeroes the
        // stub token count; the conversational policy retains it so the post-turn read is meaningful.
        await using var client = await fixture.CreateChatClientAsync(new ConversationalChatContextStrategy(), ct);
        fixture.Script.SetTokenCount(client.SessionId, 77);

        ChatTurnResult result = await client.CompleteDetailedAsync(new ChatMessage("user", "prompt"), ct);

        Assert.Equal("Hello world", result.Text);
        Assert.Equal("stop", result.FinishReason);
        Assert.Equal(77, result.PastTokens);
    }

    [Fact]
    public async Task StreamDetailedAsync_TerminalErrorSurfacesThroughEnumeration()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
            await hub.Clients.Caller.ReceiveError("stub diagnostics failure");

        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (ChatTokenDelta delta in client.StreamDetailedAsync(new ChatMessage("user", "prompt"), ct))
            {
                _ = delta;
            }
        });

        Assert.Contains("stub diagnostics failure", exception.Message, StringComparison.Ordinal);
    }
}
