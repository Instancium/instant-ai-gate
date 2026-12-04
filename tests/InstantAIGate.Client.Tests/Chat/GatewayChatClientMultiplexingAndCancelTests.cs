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
using InstantAIGate.Core.Exceptions;

/// <summary>
/// End-to-end transport proofs for Wave 2 (ADR-0001 G1 and G2):
/// 1. Two independent sessions sharing one <see cref="Transport.IGatewayConnection"/> execute
///    concurrently in parallel (no connection-wide turn gate) and route errors strictly by SessionId.
/// 2. Cancelling a streaming turn locally dispatches <c>CancelGeneration(sessionId)</c> to the server
///    hub while the prompt invocation is still in flight.
/// </summary>
public sealed class GatewayChatClientMultiplexingAndCancelTests
{
    private static readonly TimeSpan RendezvousTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task StreamAsync_TwoSessionsOnSharedConnection_ExecuteConcurrentlyInParallel()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        var connection = await fixture.CreateSharedConnectionAsync(ct);
        await using var clientA = fixture.CreateChatClientOn(connection, new StatelessChatContextStrategy());
        await using var clientB = fixture.CreateChatClientOn(connection, new StatelessChatContextStrategy());

        string sessionA = clientA.SessionId;
        var sessionAEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionBEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            if (string.Equals(sessionId, sessionA, StringComparison.Ordinal))
            {
                await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "a1"));
                sessionAEntered.TrySetResult();
                await sessionBEntered.Task.WaitAsync(RendezvousTimeout, hub.Context.ConnectionAborted);
                await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "a2"));
                await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, string.Empty, true, "stop"));
                return;
            }

            await sessionAEntered.Task.WaitAsync(RendezvousTimeout, hub.Context.ConnectionAborted);
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "b1"));
            sessionBEntered.TrySetResult();
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "b2"));
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, string.Empty, true, "stop"));
        };

        var tokensA = new List<string>();
        var tokensB = new List<string>();

        Task turnA = clientA.StreamAsync(
            new ChatMessage("user", "prompt-a"),
            t =>
            {
                tokensA.Add(t);
                return Task.CompletedTask;
            },
            ct);

        Task turnB = clientB.StreamAsync(
            new ChatMessage("user", "prompt-b"),
            t =>
            {
                tokensB.Add(t);
                return Task.CompletedTask;
            },
            ct);

        await Task.WhenAll(turnA, turnB).WaitAsync(RendezvousTimeout, ct);

        Assert.Equal(["a1", "a2"], tokensA);
        Assert.Equal(["b1", "b2"], tokensB);
    }

    [Fact]
    public async Task StreamAsync_ErrorInSecondSession_RoutesToSecondSessionWithoutFaultingFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        var connection = await fixture.CreateSharedConnectionAsync(ct);
        await using var clientA = fixture.CreateChatClientOn(connection, new StatelessChatContextStrategy());
        await using var clientB = fixture.CreateChatClientOn(connection, new StatelessChatContextStrategy());

        string sessionA = clientA.SessionId;
        var firstTokenObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondErrorEmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            if (string.Equals(sessionId, sessionA, StringComparison.Ordinal))
            {
                await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "a1"));
                firstTokenObserved.TrySetResult();
                await secondErrorEmitted.Task.WaitAsync(RendezvousTimeout, hub.Context.ConnectionAborted);
                await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "a2"));
                await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, string.Empty, true, "stop"));
                return;
            }

            await hub.Clients.Caller.ReceiveError(new GatewayErrorEnvelope(
                sessionId,
                GatewayErrorCode.SessionNotFound,
                "second session failure"));
            secondErrorEmitted.TrySetResult();
        };

        var tokensA = new List<string>();
        Task turnA = clientA.StreamAsync(
            new ChatMessage("user", "prompt-a"),
            t =>
            {
                tokensA.Add(t);
                return Task.CompletedTask;
            },
            ct);

        await firstTokenObserved.Task.WaitAsync(RendezvousTimeout, ct);

        GatewayOperationException errorB = await Assert.ThrowsAsync<GatewayOperationException>(
            () => clientB.StreamAsync(new ChatMessage("user", "prompt-b"), _ => Task.CompletedTask, ct));

        await turnA.WaitAsync(RendezvousTimeout, ct);

        Assert.Equal(["a1", "a2"], tokensA);
        Assert.Equal(clientB.SessionId, errorB.SessionId);
        Assert.Equal(GatewayErrorCode.SessionNotFound, errorB.ErrorCode);
        Assert.Contains("second session failure", errorB.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamAsync_LocalCancellation_DeliversCancelGenerationRpcToServer()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();

        var cancelArrived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Script.CancelHandler = async (hub, sessionId) =>
        {
            cancelArrived.TrySetResult(sessionId);
            await hub.Clients.Caller.ReceiveTokenDelta(
                new SessionTokenDelta(sessionId, string.Empty, IsDone: true, FinishReason: "cancelled"));
        };

        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "first"));
            await cancelArrived.Task.WaitAsync(RendezvousTimeout, hub.Context.ConnectionAborted);
        };

        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);
        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.StreamAsync(
                new ChatMessage("user", "long generation"),
                _ =>
                {
                    localCts.Cancel();
                    return Task.CompletedTask;
                },
                localCts.Token));

        string cancelledSessionId = await cancelArrived.Task.WaitAsync(RendezvousTimeout, ct);
        Assert.Equal(client.SessionId, cancelledSessionId);
        Assert.Contains(client.SessionId, fixture.Script.CancelledSessions);
    }
}
