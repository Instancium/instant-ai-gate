namespace InstantAIGate.Client.Context;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Implements a multi-turn KV-cache strategy that joins the session once on the first turn,
/// retains the KV-cache across subsequent turns, and soft-releases the session on disposal.
/// Avoids re-evaluating prior conversation history on every turn.
/// <para>
/// RECONNECT STRICTNESS (1.7.1): the gateway evicts sessions after the disconnect grace period,
/// so "joined once" is not proof of a live KV-cache. This strategy delegates reconnect detection
/// to <see cref="SessionReconnectGuard"/> and seals every turn by reading GetSessionTokenCount
/// (one additional RPC per turn) to maintain a monotonic baseline. After a reconnect the retained
/// token count must be at least that baseline; any shortfall throws <see cref="GatewaySessionLostException"/>
/// and latches the strategy as faulted — callers must recreate the chat client rather than
/// silently continuing on an evicted or polluted cache.
/// </para>
/// <para>
/// TESTABILITY: session lifecycle RPCs flow through the internal <see cref="IGatewaySessionCommands"/>
/// seam; the internal constructor accepts a factory so unit tests can substitute a deterministic fake
/// without a live hub. The public parameterless constructor preserves the production behavior.
/// Not thread-safe: owned by a single chat client that serializes turns.
/// </para>
/// </summary>
public sealed class ConversationalChatContextStrategy : IChatContextStrategy
{
    private readonly SessionReconnectGuard _guard = new();
    private readonly Func<IChatSessionScope, IGatewaySessionCommands> _commandsFactory;
    private int? _expectedTokens;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConversationalChatContextStrategy"/> class
    /// bound to the live SignalR hub transport.
    /// </summary>
    public ConversationalChatContextStrategy()
        : this(null)
    {
    }

    /// <summary>
    /// Initializes a new instance with an explicit session-commands factory (test seam).
    /// WHY internal: the seam type is internal by design and must not leak into the public API surface.
    /// </summary>
    /// <param name="commandsFactory">
    /// Factory resolving the commands adapter from the active scope, or <c>null</c> for the default hub adapter.
    /// </param>
    internal ConversationalChatContextStrategy(Func<IChatSessionScope, IGatewaySessionCommands>? commandsFactory)
    {
        _commandsFactory = commandsFactory ?? HubGatewaySessionCommands.FromScope;
    }

    /// <inheritdoc />
    public async Task PrepareTurnAsync(IChatSessionScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        IGatewaySessionCommands commands = _commandsFactory(scope);
        await _guard.EnsureJoinedAsync(
            commands,
            scope.SessionId,
            scope.RepoId,
            _expectedTokens,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SealTurnAsync(IChatSessionScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!_guard.IsJoined || _guard.IsFaulted)
        {
            return;
        }

        IGatewaySessionCommands commands = _commandsFactory(scope);
        int actual = await commands.GetTokenCountAsync(scope.SessionId, cancellationToken).ConfigureAwait(false);

        // WHY strict: conversational turns only append tokens; any decrease means the session was
        // evicted or mutated outside this client. A zero count on the very first turn is NOT treated
        // as loss — the turn may have failed before any decode (e.g. rejected payload, queue full),
        // leaving a legitimately empty but alive session.
        if (_expectedTokens is int expected && actual < expected)
        {
            _guard.Fault();
            throw new GatewaySessionLostException(
                scope.SessionId,
                $"the server retains {actual} tokens, which is below the previously verified count {expected}. " +
                "The session was evicted or its KV-cache was mutated outside this client.");
        }

        _expectedTokens = actual;
    }

    /// <inheritdoc />
    public async Task CloseAsync(IChatSessionScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!_guard.IsJoined)
        {
            return;
        }

        try
        {
            IGatewaySessionCommands commands = _commandsFactory(scope);
            await commands.LeaveAsync(scope.SessionId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _guard.Reset();
            _expectedTokens = null;
        }
    }
}
