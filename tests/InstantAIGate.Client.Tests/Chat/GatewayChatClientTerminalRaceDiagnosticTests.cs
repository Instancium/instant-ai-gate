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
/// Controlled A/B experiment isolating a suspected race between the prompt RPC completion and
/// terminal push callbacks.
/// WHY THIS EXISTS: the chat transport completes the token channel twice — once from the
/// ReceiveError / ReceiveContextOverflow handler and once unconditionally after the prompt
/// invocation returns. ChannelWriter.TryComplete honors only the first call, so whichever path
/// wins determines whether the caller observes a failure or a silent successful completion.
/// The failing tests let the stub hub return immediately after emitting the terminal callback,
/// mirroring the real GatewayHub.SendPromptDelta catch blocks. These variants hold the invocation
/// open for a fixed interval after the same emission. Green here plus red in the immediate-return
/// variants proves the outcome is decided by completion ordering rather than by handler wiring,
/// deserialization, or session filtering.
/// The hold is a diagnostic instrument, not an assumption about production server behavior.
/// </summary>
public sealed class GatewayChatClientTerminalRaceDiagnosticTests
{
    /// <summary>
    /// Interval the stub keeps the prompt invocation open after emitting a terminal callback,
    /// removing the completion-versus-callback ordering ambiguity.
    /// </summary>
    private static readonly TimeSpan PostCallbackHold = TimeSpan.FromMilliseconds(250);

    [Fact]
    public async Task Diagnostic_ReceiveError_WithHeldInvocation_SurfacesInvalidOperationException()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            await hub.Clients.Caller.ReceiveError("stub operational failure");
            await Task.Delay(PostCallbackHold, hub.Context.ConnectionAborted);
        };

        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.StreamAsync(new ChatMessage("user", "prompt"), _ => Task.CompletedTask, ct));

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
