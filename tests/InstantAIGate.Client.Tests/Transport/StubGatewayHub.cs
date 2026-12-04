namespace InstantAIGate.Client.Tests.Transport;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Dtos.Status;
using Microsoft.AspNetCore.SignalR;

/// <summary>
/// Typed server-to-client contract mirroring the gateway push callbacks exercised by chat streaming.
/// WHY TYPED: the stub emits through a compile-checked interface instead of magic strings, so a DTO
/// change breaks the test build rather than silently producing a payload the SDK cannot deserialize.
/// </summary>
public interface IStubGatewayClient
{
    /// <summary>Delivers one streamed token delta or the terminal completion marker.</summary>
    Task ReceiveTokenDelta(SessionTokenDelta delta);

    /// <summary>Delivers a session-addressed operational failure envelope (ADR-0001 G2).</summary>
    Task ReceiveError(GatewayErrorEnvelope error);

    /// <summary>Delivers a context-window overflow report for a session.</summary>
    Task ReceiveContextOverflow(ContextOverflowReport report);

    /// <summary>Confirms that a session was released or destroyed.</summary>
    Task ReceiveSessionClosed(string sessionId);

    /// <summary>Delivers the gateway operational snapshot used for readiness gating.</summary>
    Task ReceiveGatewayStatus(GatewayStatusDetails status);
}

/// <summary>
/// In-process stand-in for the gateway hub, exposing the Data Plane methods the chat streaming,
/// cancellation, and context surgery paths invoke. Method names intentionally match <c>IGatewayHub</c>
/// so the SDK's nameof-derived constants resolve against it unchanged.
/// WHY A STUB HUB: it proves the SDK transport (concurrent prompt pump, channel completion,
/// session multiplexing, error routing, graceful cancellation) without a live server or a native
/// model, and lets each test script the exact server behavior deterministically.
/// </summary>
public sealed class StubGatewayHub : Hub<IStubGatewayClient>
{
    private readonly StubGatewayScript _script;

    /// <summary>
    /// Initializes a new instance of the <see cref="StubGatewayHub"/> class.
    /// </summary>
    /// <param name="script">The shared, test-controlled behavior script.</param>
    public StubGatewayHub(StubGatewayScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        _script = script;
    }

    /// <summary>Returns the scripted operational snapshot consumed by readiness gating.</summary>
    public Task<GatewayStatusDetails> GetGatewayStatus() => Task.FromResult(_script.Status);

    /// <summary>Records the session join so tests can assert lifecycle calls.</summary>
    public Task JoinSession(string sessionId, string repoId)
    {
        _script.RecordJoin(sessionId);
        return Task.CompletedTask;
    }

    /// <summary>Soft-releases the session and confirms closure to the caller.</summary>
    public Task LeaveSession(string sessionId)
    {
        _script.SetTokenCount(sessionId, 0);
        return Clients.Caller.ReceiveSessionClosed(sessionId);
    }

    /// <summary>Hard-destroys the session and confirms closure to the caller.</summary>
    public Task DestroySession(string sessionId)
    {
        _script.SetTokenCount(sessionId, 0);
        return Clients.Caller.ReceiveSessionClosed(sessionId);
    }

    /// <summary>Returns the scripted cached token count for the session.</summary>
    public Task<int> GetSessionTokenCount(string sessionId) =>
        Task.FromResult(_script.GetTokenCount(sessionId));

    /// <summary>Truncates the scripted token count, mirroring deterministic rollback semantics.</summary>
    public Task RollbackSession(string sessionId, int targetPosition)
    {
        _script.SetTokenCount(sessionId, targetPosition);
        return Task.CompletedTask;
    }

    /// <summary>Reduces the scripted token count, mirroring sliding-window eviction semantics.</summary>
    public Task ShiftSessionCache(string sessionId, int startPos, int count)
    {
        _script.SetTokenCount(sessionId, Math.Max(0, _script.GetTokenCount(sessionId) - count));
        return Task.CompletedTask;
    }

    /// <summary>
    /// Records a client-initiated graceful generation cancellation (ADR-0001 G1) and invokes the
    /// optional scripted handler so tests can release or signal an in-flight prompt.
    /// </summary>
    public async Task CancelGeneration(string sessionId)
    {
        _script.RecordCancel(sessionId);
        Func<StubGatewayHub, string, Task>? handler = _script.CancelHandler;
        if (handler is not null)
        {
            await handler(this, sessionId).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Simulates pure KV-cache message prefill (ADR-0001 G3), advancing the scripted token count
    /// or delegating to the optional scripted handler.
    /// </summary>
    public async Task DecodeSessionMessages(string sessionId, IReadOnlyList<ChatMessage> messages)
    {
        Func<StubGatewayHub, string, IReadOnlyList<ChatMessage>, Task>? handler = _script.DecodeHandler;
        if (handler is not null)
        {
            await handler(this, sessionId, messages).ConfigureAwait(false);
            return;
        }

        _script.SetTokenCount(sessionId, _script.GetTokenCount(sessionId) + (messages.Count * 10));
    }

    /// <summary>
    /// Executes the test-supplied prompt behavior. When no handler is configured the hub emits an
    /// empty completed turn, so a test that forgets to script a scenario fails on assertions
    /// instead of hanging.
    /// </summary>
    public async Task SendPromptDelta(string sessionId, ChatMessage deltaMessage)
    {
        Func<StubGatewayHub, string, ChatMessage, Task>? handler = _script.PromptHandler;
        if (handler is null)
        {
            await Clients.Caller.ReceiveTokenDelta(
                new SessionTokenDelta(sessionId, string.Empty, true, "stop"));
            return;
        }

        await handler(this, sessionId, deltaMessage);
    }
}

