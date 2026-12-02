namespace InstantAIGate.Client.Tests.Chat;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Chat;
using InstantAIGate.Client.Context;
using InstantAIGate.Client.Tests.Transport;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;

/// <summary>
/// End-to-end proof of the D2 DoD: two chat clients sharing one connection must not cross-fault.
/// WHY THIS SHAPE: the first turn is held open while the second turn starts, so without the
/// connection-scoped gate the second session's bare-string ReceiveError would complete the first
/// session's channel. With the gate the second turn cannot subscribe until the first turn seals,
/// therefore the first stream completes cleanly and only the second observes the failure.
/// The hold is released deterministically through a semaphore, not a delay.
/// </summary>
public sealed class GatewayChatClientTurnGateTests
{
    [Fact]
    public async Task StreamAsync_ErrorInSecondSession_DoesNotFaultFirstSession()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        using var firstTokenObserved = new SemaphoreSlim(0, 1);
        using var holdFirstTurn = new SemaphoreSlim(0, 1);

        var connection = await fixture.CreateSharedConnectionAsync(ct);
        await using var clientA = fixture.CreateChatClientOn(connection, new StatelessChatContextStrategy());
        await using var clientB = fixture.CreateChatClientOn(connection, new StatelessChatContextStrategy());
        string firstSession = clientA.SessionId;

        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            if (string.Equals(sessionId, firstSession, StringComparison.Ordinal))
            {
                await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "a1"));
                firstTokenObserved.Release();
                await holdFirstTurn.WaitAsync(hub.Context.ConnectionAborted);
                await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "a2"));
                await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, string.Empty, true, "stop"));
                return;
            }

            await hub.Clients.Caller.ReceiveError("second session failure");
        };

        var firstTokens = new List<string>();
        Task firstTurn = clientA.StreamAsync(
            new ChatMessage("user", "prompt-a"),
            token =>
            {
                firstTokens.Add(token);
                return Task.CompletedTask;
            },
            ct);

        await firstTokenObserved.WaitAsync(ct);

        Task<InvalidOperationException> secondTurn = Assert.ThrowsAsync<InvalidOperationException>(
            () => clientB.StreamAsync(new ChatMessage("user", "prompt-b"), _ => Task.CompletedTask, ct));

        holdFirstTurn.Release();

        await firstTurn;
        InvalidOperationException secondError = await secondTurn;

        Assert.Equal(["a1", "a2"], firstTokens);
        Assert.Contains("second session failure", secondError.Message, StringComparison.Ordinal);
    }
}
