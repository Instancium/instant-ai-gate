namespace InstantAIGate.Client.Context;

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Core.Dtos.Inference;

/// <summary>
/// Transport-agnostic seam over the gateway session lifecycle RPCs consumed by
/// <see cref="IChatContextStrategy"/> implementations and <see cref="GatewayChatContextSurgery"/>.
/// WHY: <see cref="IChatSessionScope.Hub"/> exposes a concrete SignalR <c>HubConnection</c>,
/// so KV-cache verification, reconnect handling, rollback, and re-decode logic could previously
/// only be exercised against a live server. Strategies and surgery depend on this seam instead;
/// production code resolves the default hub adapter while unit tests inject a deterministic fake.
/// The public <see cref="IChatSessionScope"/> contract is intentionally left unchanged.
/// </summary>
internal interface IGatewaySessionCommands
{
    /// <summary>
    /// Gets the current transport connection identifier, or <c>null</c> when the transport is
    /// not connected. Reconnect-aware strategies compare successive values to detect that the
    /// server-side session binding must be re-established and verified.
    /// </summary>
    string? ConnectionId { get; }

    /// <summary>
    /// Creates or resumes the server-side session and binds it to the current connection.
    /// The gateway reports failures through the ReceiveError callback instead of faulting the
    /// invocation, so callers must verify the resulting KV-cache state separately.
    /// </summary>
    /// <param name="sessionId">The unique session identifier.</param>
    /// <param name="repoId">The target model repository identifier, or empty for the primary model.</param>
    /// <param name="cancellationToken">A token to cancel the RPC.</param>
    Task JoinAsync(string sessionId, string repoId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-releases the session, returning its native context to the model pool.
    /// </summary>
    /// <param name="sessionId">The unique session identifier.</param>
    /// <param name="cancellationToken">A token to cancel the RPC.</param>
    Task LeaveAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Hard-destroys the session slot, permanently freeing its native context and KV-cache.
    /// </summary>
    /// <param name="sessionId">The unique session identifier.</param>
    /// <param name="cancellationToken">A token to cancel the RPC.</param>
    Task DestroyAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Truncates the session KV-cache suffix to the specified token boundary.
    /// Verification of the resulting token count remains the caller's responsibility.
    /// </summary>
    /// <param name="sessionId">The unique session identifier.</param>
    /// <param name="targetPosition">The token index to roll back to.</param>
    /// <param name="cancellationToken">A token to cancel the RPC.</param>
    Task RollbackAsync(string sessionId, int targetPosition, CancellationToken cancellationToken = default);

    /// <summary>
    /// Evicts an intermediate KV-cache range and shifts the suffix backward.
    /// Only valid on CPU / plain KV-cache profiles; GPU or FlashAttention configurations reject it.
    /// </summary>
    /// <param name="sessionId">The unique session identifier.</param>
    /// <param name="startPos">The starting token offset of the range to remove.</param>
    /// <param name="count">The number of tokens to remove.</param>
    /// <param name="cancellationToken">A token to cancel the RPC.</param>
    Task ShiftAsync(string sessionId, int startPos, int count, CancellationToken cancellationToken = default);

    /// <summary>
    /// Prefills the supplied messages directly into the session's KV-cache without generating
    /// assistant tokens (ADR-0001 G3). Verification of the resulting token count remains the
    /// caller's responsibility.
    /// </summary>
    /// <param name="sessionId">The unique session identifier.</param>
    /// <param name="messages">The ordered messages to decode into the session KV-cache.</param>
    /// <param name="cancellationToken">A token to cancel the RPC.</param>
    Task DecodeMessagesAsync(
        string sessionId,
        IReadOnlyList<ChatMessage> messages,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the current cached token count
    /// This is the canonical verification primitive for every lifecycle mutation.
    /// </summary>
    /// <param name="sessionId">The unique session identifier.</param>
    /// <param name="cancellationToken">A token to cancel the RPC.</param>
    /// <returns>The number of tokens currently stored in the session KV-cache.</returns>
    Task<int> GetTokenCountAsync(string sessionId, CancellationToken cancellationToken = default);
}
