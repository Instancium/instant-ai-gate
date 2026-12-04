namespace InstantAIGate.Client.Tests.Chat;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Chat;
using InstantAIGate.Client.Context;
using InstantAIGate.Client.Tests.Transport;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Exceptions;
using Microsoft.AspNetCore.SignalR;

/// <summary>
/// Transport-level proof that chat streaming works end to end against the real SignalR stack:
/// ordered delivery, completion, session isolation, structured error surfacing without hangs,
/// and cancellation.
/// WHY THESE TESTS: every scenario is scripted on an in-memory hub, making the guarantees
/// repeatable without a live gateway or a native model.
/// </summary>
public sealed class GatewayChatClientStreamingTests
{
    [Fact]
    public async Task StreamAsync_DeliversAllTokensInOrderAndCompletes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "alpha"));
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "beta"));
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "gamma"));
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, string.Empty, true, "stop"));
        };
        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);
        var tokens = new List<string>();
        await foreach (string token in client.StreamAsync("prompt", ct))
        {
            tokens.Add(token);
        }

        Assert.Equal(["alpha", "beta", "gamma"], tokens);
    }

    [Fact]
    public async Task CompleteAsync_AggregatesStreamedTokensIntoFullResponse()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "Hello"));
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, " "));
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "world"));
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, string.Empty, true, "stop"));
        };
        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);
        string result = await client.CompleteAsync("prompt", ct);
        Assert.Equal("Hello world", result);
    }

    [Fact]
    public async Task StreamAsync_IgnoresContentCompletionAndErrorsFromForeignSession()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta("foreign-session", "leaked"));
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta("foreign-session", string.Empty, true, "stop"));
            await hub.Clients.Caller.ReceiveError(new GatewayErrorEnvelope(
                "foreign-session",
                GatewayErrorCode.InferenceFailed,
                "foreign failure"));
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "own"));
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, string.Empty, true, "stop"));
        };
        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);
        var tokens = new List<string>();
        await foreach (string token in client.StreamAsync("prompt", ct))
        {
            tokens.Add(token);
        }

        Assert.Equal(["own"], tokens);
    }

    [Fact]
    public async Task StreamAsync_FaultedPromptInvocation_SurfacesHubExceptionWithoutHanging()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        fixture.Script.PromptHandler = (hub, sessionId, _) => throw new HubException("stub inference failure");
        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);
        var exception = await Assert.ThrowsAsync<HubException>(
            () => client.StreamAsync(new ChatMessage("user", "prompt"), _ => Task.CompletedTask, ct));
        Assert.Contains("stub inference failure", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamAsync_ReceiveError_CompletesTurnWithGatewayOperationException()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
            await hub.Clients.Caller.ReceiveError(new GatewayErrorEnvelope(
                sessionId,
                GatewayErrorCode.InferenceFailed,
                "stub operational failure"));
        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);
        var exception = await Assert.ThrowsAsync<GatewayOperationException>(
            () => client.StreamAsync(new ChatMessage("user", "prompt"), _ => Task.CompletedTask, ct));
        Assert.Equal(client.SessionId, exception.SessionId);
        Assert.Equal(GatewayErrorCode.InferenceFailed, exception.ErrorCode);
        Assert.Contains("stub operational failure", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamAsync_ContextOverflowForOwnSession_ThrowsContextOverflowException()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
            await hub.Clients.Caller.ReceiveContextOverflow(
                new ContextOverflowReport(sessionId, 4000, 200, 256, 4096));
        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);
        var exception = await Assert.ThrowsAsync<ContextOverflowException>(
            () => client.StreamAsync(new ChatMessage("user", "prompt"), _ => Task.CompletedTask, ct));
        Assert.Equal(client.SessionId, exception.SessionId);
        Assert.Equal(4096, exception.ContextSize);
    }

    [Fact]
    public async Task StreamAsync_SessionClosedForOwnSession_ThrowsIOException()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
            await hub.Clients.Caller.ReceiveSessionClosed(sessionId);
        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);
        await Assert.ThrowsAsync<IOException>(
            () => client.StreamAsync(new ChatMessage("user", "prompt"), _ => Task.CompletedTask, ct));
    }

    [Fact]
    public async Task StreamAsync_CancellationDuringStream_StopsEnumeration()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            try
            {
                for (int i = 0; i < 10; i++)
                {
                    await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, $"t{i}"));
                    await Task.Delay(50, hub.Context.ConnectionAborted);
                }

                await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, string.Empty, true, "stop"));
            }
            catch (OperationCanceledException)
            {
            }
        };
        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.StreamAsync(
                new ChatMessage("user", "prompt"),
                _ =>
                {
                    cts.Cancel();
                    return Task.CompletedTask;
                },
                cts.Token));
    }
}
