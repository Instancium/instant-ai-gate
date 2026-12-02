namespace InstantAIGate.Client.Context;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Shared reconnect-awareness and KV-cache verification component for the built-in
/// session-retaining strategies (Conversational and Checkpointed).
/// WHY: the gateway binds sessions to a SignalR ConnectionId and evicts them after the
/// disconnect grace period; a strategy that only remembers "I joined once" silently
/// continues on an evicted (empty) cache after a network blip. This guard re-joins when
/// the connection identity changes and verifies the retained token count against the
/// caller's expected minimum, latching a fault so a compromised session can never be
/// reused silently. Operates exclusively through <see cref="IGatewaySessionCommands"/>
/// so the behavior is unit-testable without a live hub.
/// Not thread-safe: owned by a single chat client that serializes turns.
/// </summary>
internal sealed class SessionReconnectGuard
{
    private bool _joined;
    private string? _joinedConnectionId;
    private bool _faulted;

    /// <summary>
    /// Gets a value indicating whether a join has been performed and not yet reset.
    /// Strategies use this to skip sealing/closing work for sessions that were never joined.
    /// </summary>
    public bool IsJoined => _joined;

    /// <summary>
    /// Gets a value indicating whether KV-cache integrity verification has failed.
    /// Once faulted, every subsequent <see cref="EnsureJoinedAsync"/> throws until <see cref="Reset"/>.
    /// </summary>
    public bool IsFaulted => _faulted;

    /// <summary>
    /// Ensures the session is joined on the current connection and, when an expected token
    /// minimum is supplied, verifies the server still retains at least that many tokens.
    /// A repeated call on an unchanged connection performs no RPCs.
    /// </summary>
    /// <param name="commands">The transport seam used to dispatch lifecycle RPCs.</param>
    /// <param name="sessionId">The unique session identifier.</param>
    /// <param name="repoId">The target model repository identifier, or empty for the primary model.</param>
    /// <param name="minimumExpectedTokens">
    /// The token count the session must still retain (last sealed count or pinned checkpoint),
    /// or <c>null</c> when there is nothing to verify yet (first join).
    /// </param>
    /// <param name="cancellationToken">A token to cancel the RPCs.</param>
    /// <exception cref="GatewaySessionLostException">
    /// Thrown when the guard is already faulted, the retained token count fell below the
    /// expected minimum after reconnect, or the verification read itself failed.
    /// </exception>
    public async Task EnsureJoinedAsync(
        IGatewaySessionCommands commands,
        string sessionId,
        string repoId,
        int? minimumExpectedTokens,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(repoId);

        if (_faulted)
        {
            throw new GatewaySessionLostException(
                sessionId,
                "KV-cache integrity verification failed on a previous turn. " +
                "Recreate the chat client and warm up the session again.");
        }

        string? connectionId = commands.ConnectionId;
        if (_joined && string.Equals(_joinedConnectionId, connectionId, StringComparison.Ordinal))
        {
            return;
        }

        await commands.JoinAsync(sessionId, repoId, cancellationToken).ConfigureAwait(false);
        _joined = true;
        _joinedConnectionId = connectionId;

        if (minimumExpectedTokens is not int expected)
        {
            return;
        }

        int actual;
        try
        {
            actual = await commands.GetTokenCountAsync(sessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _faulted = true;
            throw new GatewaySessionLostException(
                sessionId,
                "failed to verify the retained token count after reconnect.",
                ex);
        }

        if (actual < expected)
        {
            _faulted = true;
            throw new GatewaySessionLostException(
                sessionId,
                $"the server retains {actual} tokens after reconnect, which is below the expected minimum {expected}. " +
                "The session was likely evicted after the disconnect grace period expired.");
        }
    }

    /// <summary>
    /// Latches the fault flag from an external verification failure (for example a failed
    /// rollback in the checkpointed strategy) so subsequent turns refuse to reuse the session.
    /// </summary>
    public void Fault() => _faulted = true;

    /// <summary>
    /// Clears the join tracking and fault latch after the session has been released or destroyed.
    /// </summary>
    public void Reset()
    {
        _joined = false;
        _joinedConnectionId = null;
        _faulted = false;
    }
}
