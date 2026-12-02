namespace InstantAIGate.Client.Context;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Implements a zero-retention KV-cache strategy that joins a fresh session before each turn
/// and hard-destroys it immediately after the turn completes. Prevents cross-request state leakage
/// for single-shot prompts and independent batch requests.
/// <para>
/// RECONNECT SEMANTICS: no reconnect tracking is required — every turn performs an explicit
/// JoinSession on the current connection, so a changed ConnectionId is naturally re-bound,
/// and the post-turn DestroySession guarantees no stale server-side state survives.
/// </para>
/// <para>
/// TESTABILITY: lifecycle RPCs flow through the internal <see cref="IGatewaySessionCommands"/>
/// seam; the internal constructor accepts a factory so unit tests can substitute a deterministic
/// fake without a live hub. The public parameterless constructor preserves production behavior.
/// </para>
/// </summary>
public sealed class StatelessChatContextStrategy : IChatContextStrategy
{
    private readonly Func<IChatSessionScope, IGatewaySessionCommands> _commandsFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="StatelessChatContextStrategy"/> class
    /// bound to the live SignalR hub transport.
    /// </summary>
    public StatelessChatContextStrategy()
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
    internal StatelessChatContextStrategy(Func<IChatSessionScope, IGatewaySessionCommands>? commandsFactory)
    {
        _commandsFactory = commandsFactory ?? HubGatewaySessionCommands.FromScope;
    }

    /// <inheritdoc />
    public async Task PrepareTurnAsync(IChatSessionScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        IGatewaySessionCommands commands = _commandsFactory(scope);
        await commands.JoinAsync(scope.SessionId, scope.RepoId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SealTurnAsync(IChatSessionScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        IGatewaySessionCommands commands = _commandsFactory(scope);
        await commands.DestroyAsync(scope.SessionId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task CloseAsync(IChatSessionScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return Task.CompletedTask;
    }
}
