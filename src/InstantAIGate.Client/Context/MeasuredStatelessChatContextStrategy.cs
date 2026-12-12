namespace InstantAIGate.Client.Context;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Stateless KV-cache strategy that joins a fresh session per turn, reads the authoritative
/// cached token count immediately before destruction, and hard-destroys the session slot.
/// WHY: <see cref="StatelessChatContextStrategy"/> destroys the session before callers can
/// observe token counts, making stateless benchmark throughput measurement impossible without
/// an extra server feature.
/// </summary>
public sealed class MeasuredStatelessChatContextStrategy : IChatContextStrategy
{
    private readonly Func<IChatSessionScope, IGatewaySessionCommands> _commandsFactory;
    private int _lastTurnTokens;

    /// <summary>
    /// Initializes a new instance of the <see cref="MeasuredStatelessChatContextStrategy"/> class
    /// bound to the live SignalR hub transport.
    /// </summary>
    public MeasuredStatelessChatContextStrategy()
        : this(null)
    {
    }

    /// <summary>
    /// Initializes a new instance with an explicit session-commands factory (test seam).
    /// </summary>
    /// <param name="commandsFactory">
    /// Factory resolving the commands adapter from the active scope, or <c>null</c> for the default hub adapter.
    /// </param>
    internal MeasuredStatelessChatContextStrategy(
        Func<IChatSessionScope, IGatewaySessionCommands>? commandsFactory)
    {
        _commandsFactory = commandsFactory ?? HubGatewaySessionCommands.FromScope;
    }

    /// <summary>
    /// Gets the authoritative token count observed on the gateway immediately prior to
    /// destroying the most recently sealed stateless turn.
    /// </summary>
    public int LastTurnTokens => Volatile.Read(ref _lastTurnTokens);

    /// <inheritdoc />
    public async Task PrepareTurnAsync(IChatSessionScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        Volatile.Write(ref _lastTurnTokens, 0);
        IGatewaySessionCommands commands = _commandsFactory(scope);
        await commands.JoinAsync(scope.SessionId, scope.RepoId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SealTurnAsync(IChatSessionScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        IGatewaySessionCommands commands = _commandsFactory(scope);
        try
        {
            int count = await commands.GetTokenCountAsync(scope.SessionId, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _lastTurnTokens, Math.Max(0, count));
        }
        catch
        {
            // Token read failure during turn cleanup must never leak a native session slot.
        }
        finally
        {
            await commands.DestroyAsync(scope.SessionId, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task CloseAsync(IChatSessionScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return Task.CompletedTask;
    }
}