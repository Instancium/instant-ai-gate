namespace InstantAIGate.Client.Context;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Transport;
using InstantAIGate.Core.Dtos.Inference;
using Microsoft.AspNetCore.SignalR.Client;

/// <summary>
/// Default <see cref="IGatewaySessionCommands"/> adapter forwarding to the live SignalR hub.
/// WHY: wire method names stay centralized in <see cref="GatewayHubMethods"/> and invocation
/// semantics are preserved exactly, including the server convention of reporting Join/Rollback
/// failures via the ReceiveError callback rather than faulting the invocation. Integrity
/// verification therefore remains with the calling strategy or surgery orchestrator, not this adapter.
/// </summary>
internal sealed class HubGatewaySessionCommands : IGatewaySessionCommands
{
    private readonly HubConnection _hub;

    /// <summary>
    /// Initializes a new instance of the <see cref="HubGatewaySessionCommands"/> class.
    /// </summary>
    /// <param name="hub">The connected gateway hub used to dispatch session lifecycle RPCs.</param>
    public HubGatewaySessionCommands(HubConnection hub)
    {
        ArgumentNullException.ThrowIfNull(hub);
        _hub = hub;
    }

    /// <inheritdoc />
    public string? ConnectionId => _hub.ConnectionId;

    /// <summary>
    /// Resolves the default commands adapter for a session scope. Used as the fallback factory
    /// by the built-in strategies when no test seam is injected.
    /// </summary>
    /// <param name="scope">The active session scope supplying the hub handle.</param>
    /// <returns>A commands adapter bound to the scope's hub connection.</returns>
    public static IGatewaySessionCommands FromScope(IChatSessionScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return new HubGatewaySessionCommands(scope.Hub);
    }

    /// <inheritdoc />
    public Task JoinAsync(string sessionId, string repoId, CancellationToken cancellationToken = default) =>
        _hub.InvokeAsync(GatewayHubMethods.JoinSession, sessionId, repoId, cancellationToken);

    /// <inheritdoc />
    public Task LeaveAsync(string sessionId, CancellationToken cancellationToken = default) =>
        _hub.InvokeAsync(GatewayHubMethods.LeaveSession, sessionId, cancellationToken);

    /// <inheritdoc />
    public Task DestroyAsync(string sessionId, CancellationToken cancellationToken = default) =>
        _hub.InvokeAsync(GatewayHubMethods.DestroySession, sessionId, cancellationToken);

    /// <inheritdoc />
    public Task RollbackAsync(string sessionId, int targetPosition, CancellationToken cancellationToken = default) =>
        _hub.InvokeAsync(GatewayHubMethods.RollbackSession, sessionId, targetPosition, cancellationToken);

    /// <inheritdoc />
    public Task ShiftAsync(string sessionId, int startPos, int count, CancellationToken cancellationToken = default) =>
        _hub.InvokeAsync(GatewayHubMethods.ShiftSessionCache, sessionId, startPos, count, cancellationToken);

    /// <inheritdoc />
    public Task DecodeMessagesAsync(
        string sessionId,
        IReadOnlyList<ChatMessage> messages,
        CancellationToken cancellationToken = default) =>
        _hub.InvokeAsync(GatewayHubMethods.DecodeSessionMessages, sessionId, messages, cancellationToken);

    /// <inheritdoc />
    public Task<int> GetTokenCountAsync(
        string sessionId,
        CancellationToken cancellationToken = default) =>
        _hub.InvokeAsync<int>(GatewayHubMethods.GetSessionTokenCount, sessionId, cancellationToken);
}
