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
/// Controlled A/B experiment isolating ordering between the prompt RPC completion and
/// terminal push callbacks.
/// WHY THIS EXISTS: the terminal marker (not RPC return) must govern stream completion so
/// terminal errors and overflow reports are never masked by an immediate hub return.
/// </summary>
public sealed class GatewayChatClientTerminalRaceDiagnosticTests
{
    /// <summary>
    /// Interval the stub keeps the prompt invocation open after emitting a terminal callback,
    /// removing the completion-versus-callback ordering ambiguity.
    /// </summary>
    private static readonly TimeSpan PostCallbackHold = TimeSpan.FromMilliseconds(250);

    [Fact]
    public async Task Diagnostic_ReceiveError_WithHeldInvocation_SurfacesGatewayOperationException()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            await hub.Clients.Caller.ReceiveError(new GatewayErrorEnvelope(
                sessionId,
                GatewayErrorCode.InferenceFailed,
                "stub operational failure"));
            await Task.Delay(PostCallbackHold, hub.Context.ConnectionAborted);
        };
        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);
        var exception = await Assert.ThrowsAsync<GatewayOperationException>(
            () => client.StreamAsync(new ChatMessage("user", "prompt"), _ => Task.CompletedTask, ct));
        Assert.Equal(client.SessionId, exception.SessionId);
        Assert.Equal(GatewayErrorCode.InferenceFailed, exception.ErrorCode);
        Assert.Contains("stub operational failure", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diagnostic_ContextOverflow_WithHeldInvocation_SurfacesContextOverflowException()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            await hub.Clients.Caller.ReceiveContextOverflow(
                new ContextOverflowReport(sessionId, 4000, 200, 256, 4096));
            await Task.Delay(PostCallbackHold, hub.Context.ConnectionAborted);
        };
        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);
        var exception = await Assert.ThrowsAsync<ContextOverflowException>(
            () => client.StreamAsync(new ChatMessage("user", "prompt"), _ => Task.CompletedTask, ct));
        Assert.Equal(client.SessionId, exception.SessionId);
        Assert.Equal(4096, exception.ContextSize);
    }

    [Fact]
    public async Task Diagnostic_ForeignSessionDeltas_WithHeldInvocation_YieldsOwnTokensOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta("foreign-session", "leaked"));
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta("foreign-session", string.Empty, true, "stop"));
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, "own"));
            await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, string.Empty, true, "stop"));
            await Task.Delay(PostCallbackHold, hub.Context.ConnectionAborted);
        };
        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);
        var tokens = new List<string>();
        await foreach (string token in client.StreamAsync("prompt", ct))
        {
            tokens.Add(token);
        }

        Assert.Equal(["own"], tokens);
    }
}
