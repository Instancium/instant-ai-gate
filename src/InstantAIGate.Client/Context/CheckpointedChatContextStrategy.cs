namespace InstantAIGate.Client.Context;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Prefix-preserving KV-cache strategy for checkpointed fan-out workloads (Map-Reduce and similar).
/// Semantics: the first turn is the shared warm-up prefix and is pinned at its end position when
/// the turn seals; every subsequent turn is rolled back to that pinned position, so independent
/// queries reuse the warm prefix without cross-contamination.
/// <para>
/// INTEGRITY VERIFICATION: GatewayHub reports JoinSession/RollbackSession failures through the
/// ReceiveError client callback instead of faulting the hub invocation, so a successful InvokeAsync
/// is NOT proof of success. This strategy therefore verifies every lifecycle mutation by reading
/// GetSessionTokenCount afterwards: the warm-up must have cached a positive token count, and a
/// rollback must leave exactly the pinned count. Any mismatch latches the shared
/// <see cref="SessionReconnectGuard"/> as faulted, forcing callers to recreate the client and
/// re-warm the prefix rather than silently continuing on a polluted KV-cache.
/// </para>
/// <para>
/// Reconnect-aware: join tracking and post-reconnect token verification are delegated to
/// <see cref="SessionReconnectGuard"/> (server-side sessions survive reconnects within the
/// disconnect grace period). Not thread-safe: owned by a single chat client that serializes turns.
/// </para>
/// <para>
/// TESTABILITY: session lifecycle RPCs flow through the internal <see cref="IGatewaySessionCommands"/>
/// seam; the internal constructor accepts a factory so unit tests can substitute a deterministic
/// fake without a live hub. The public parameterless constructor preserves production behavior.
/// </para>
/// </summary>
public sealed class CheckpointedChatContextStrategy : IChatContextStrategy
{
    private readonly SessionReconnectGuard _guard = new();
    private readonly Func<IChatSessionScope, IGatewaySessionCommands> _commandsFactory;
    private int? _checkpointPosition;

    /// <summary>
    /// Initializes a new instance of the <see cref="CheckpointedChatContextStrategy"/> class
    /// bound to the live SignalR hub transport.
    /// </summary>
    public CheckpointedChatContextStrategy()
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
    internal CheckpointedChatContextStrategy(Func<IChatSessionScope, IGatewaySessionCommands>? commandsFactory)
    {
        _commandsFactory = commandsFactory ?? HubGatewaySessionCommands.FromScope;
    }

    /// <summary>
    /// Gets the currently pinned KV-cache token position, or <c>null</c> before the warm-up
    /// turn has been sealed or an explicit checkpoint has been captured.
    /// </summary>
    public int? CheckpointPosition => _checkpointPosition;

    /// <summary>
    /// Explicitly queries the gateway for the current session token count and pins it as the
    /// rollback target for subsequent turns. Use this to re-pin after an additional warm-up
    /// message; the first turn is pinned automatically and does not require this call.
    /// </summary>
    /// <param name="scope">The active session scope.</param>
    /// <param name="cancellationToken">A token to cancel the query.</param>
    /// <returns>The recorded checkpoint token count.</returns>
    public async Task<int> CaptureCheckpointAsync(IChatSessionScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        IGatewaySessionCommands commands = _commandsFactory(scope);
        int count = await commands.GetTokenCountAsync(scope.SessionId, cancellationToken).ConfigureAwait(false);
        _checkpointPosition = count;
        return count;
    }

    /// <inheritdoc />
    public async Task PrepareTurnAsync(IChatSessionScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (_guard.IsFaulted)
        {
            throw new GatewaySessionLostException(
                scope.SessionId,
                "the pinned KV-cache prefix could not be restored on a previous turn. " +
                "Recreate the chat client and warm up the shared prefix again.");
        }

        IGatewaySessionCommands commands = _commandsFactory(scope);
        await _guard.EnsureJoinedAsync(
            commands,
            scope.SessionId,
            scope.RepoId,
            _checkpointPosition,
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
        if (_checkpointPosition is null)
        {
            await SealWarmupTurnAsync(scope, commands, cancellationToken).ConfigureAwait(false);
            return;
        }

        await SealCheckpointedTurnAsync(scope, commands, cancellationToken).ConfigureAwait(false);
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
            await commands.DestroyAsync(scope.SessionId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _guard.Reset();
            _checkpointPosition = null;
        }
    }

    private async Task SealWarmupTurnAsync(
        IChatSessionScope scope,
        IGatewaySessionCommands commands,
        CancellationToken cancellationToken)
    {
        int warmupTokens;
        try
        {
            warmupTokens = await commands.GetTokenCountAsync(scope.SessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _guard.Fault();
            throw new GatewaySessionLostException(
                scope.SessionId, "failed to read the warm-up token count.", ex);
        }

        if (warmupTokens <= 0)
        {
            _guard.Fault();
            throw new GatewaySessionLostException(
                scope.SessionId,
                "the warm-up turn cached no tokens. The session join or prefix inference failed " +
                "server-side; the hub surfaces such failures via ReceiveError rather than faulting the invocation.");
        }

        _checkpointPosition = warmupTokens;
    }

    private async Task SealCheckpointedTurnAsync(
        IChatSessionScope scope,
        IGatewaySessionCommands commands,
        CancellationToken cancellationToken)
    {
        int target = _checkpointPosition!.Value;
        try
        {
            await commands.RollbackAsync(scope.SessionId, target, cancellationToken).ConfigureAwait(false);
            int actual = await commands.GetTokenCountAsync(scope.SessionId, cancellationToken).ConfigureAwait(false);
            if (actual != target)
            {
                _guard.Fault();
                throw new GatewaySessionLostException(
                    scope.SessionId,
                    $"rollback verification failed: expected {target} cached tokens, but the gateway reports {actual}. " +
                    "The pinned prefix can no longer be guaranteed.");
            }
        }
        catch (GatewaySessionLostException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _guard.Fault();
            throw new GatewaySessionLostException(
                scope.SessionId, $"rollback to token position {target} failed.", ex);
        }
    }
}
