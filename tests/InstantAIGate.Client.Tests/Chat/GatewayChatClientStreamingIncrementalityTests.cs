namespace InstantAIGate.Client.Tests.Chat;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using InstantAIGate.Client.Chat;
using InstantAIGate.Client.Context;
using InstantAIGate.Client.Tests.Transport;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;

/// <summary>
/// Proves that token delivery is incremental rather than buffered until the turn completes.
/// WHY A RENDEZVOUS INSTEAD OF TIMING: asserting the final token sequence cannot distinguish
/// real-time streaming from an implementation that awaits the whole prompt RPC before draining
/// the channel — both yield identical content and order. Here the stub hub refuses to produce
/// the next fragment until the consumer acknowledges the previous one. A concurrent pump
/// completes the handshake in milliseconds; a buffering implementation deadlocks and fails on
/// the rendezvous timeout. The timeout is a deadlock detector, not a speed heuristic, so the
/// outcome is deterministic regardless of machine load.
/// </summary>
public sealed class GatewayChatClientStreamingIncrementalityTests
{
    /// <summary>
    /// Upper bound for a single consumer acknowledgement. Exceeded only when the SDK stops
    /// consuming while the prompt invocation is still in flight, i.e. when streaming regressed.
    /// </summary>
    private static readonly TimeSpan RendezvousTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task StreamAsync_CallbackConsumer_ReceivesEachFragmentBeforeNextIsProduced()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        string[] fragments = ["H", "e", "l", "l", "o"];
        var acknowledgements = Channel.CreateUnbounded<bool>();
        int serverHandlerCompleted = 0;
        bool firstFragmentArrivedWhileServerRunning = false;

        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            foreach (string fragment in fragments)
            {
                await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, fragment));

                // Rendezvous: the next fragment is produced only after the consumer observed this one.
                await acknowledgements.Reader
                    .ReadAsync(hub.Context.ConnectionAborted)
                    .AsTask()
                    .WaitAsync(RendezvousTimeout, hub.Context.ConnectionAborted);
            }

            await hub.Clients.Caller.ReceiveTokenDelta(
                new SessionTokenDelta(sessionId, string.Empty, true, "stop"));
            Interlocked.Exchange(ref serverHandlerCompleted, 1);
        };

        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);
        var received = new List<string>();

        await client.StreamAsync(
            new ChatMessage("user", "prompt"),
            token =>
            {
                if (received.Count == 0)
                {
                    firstFragmentArrivedWhileServerRunning = Volatile.Read(ref serverHandlerCompleted) == 0;
                }

                received.Add(token);
                acknowledgements.Writer.TryWrite(true);
                return Task.CompletedTask;
            },
            ct);

        Assert.True(firstFragmentArrivedWhileServerRunning);
        Assert.Equal(fragments, received);
    }

    [Fact]
    public async Task StreamAsync_PullConsumer_YieldsEachFragmentBeforeNextIsProduced()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        string[] fragments = ["H", "e", "l", "l", "o"];
        var acknowledgements = Channel.CreateUnbounded<bool>();
        int serverHandlerCompleted = 0;
        bool firstFragmentArrivedWhileServerRunning = false;

        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            foreach (string fragment in fragments)
            {
                await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, fragment));

                await acknowledgements.Reader
                    .ReadAsync(hub.Context.ConnectionAborted)
                    .AsTask()
                    .WaitAsync(RendezvousTimeout, hub.Context.ConnectionAborted);
            }

            await hub.Clients.Caller.ReceiveTokenDelta(
                new SessionTokenDelta(sessionId, string.Empty, true, "stop"));
            Interlocked.Exchange(ref serverHandlerCompleted, 1);
        };

        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);
        var received = new List<string>();

        // Pull-based path exercises the ChatClientExtensions bridge in addition to the transport pump.
        await foreach (string token in client.StreamAsync("prompt", ct))
        {
            if (received.Count == 0)
            {
                firstFragmentArrivedWhileServerRunning = Volatile.Read(ref serverHandlerCompleted) == 0;
            }

            received.Add(token);
            acknowledgements.Writer.TryWrite(true);
        }

        Assert.True(firstFragmentArrivedWhileServerRunning);
        Assert.Equal(fragments, received);
    }
}
