namespace InstantAIGate.Client.Transport;

using System;
using System.Runtime.CompilerServices;

/// <summary>
/// Resolves the single <see cref="ConnectionTurnGate"/> shared by all chat clients created over the
/// same <see cref="IGatewayConnection"/>.
/// WHY a weak table: the public <see cref="IGatewayConnection"/> contract must not gain new members
/// (compatibility rule), and the gate must not root connections in memory after consumers dispose them.
/// ConditionalWeakTable keys the gate by connection identity without extending its lifetime.
/// </summary>
internal static class ConnectionTurnGateRegistry
{
    private static readonly ConditionalWeakTable<IGatewayConnection, Lazy<ConnectionTurnGate>> Gates = new();

    /// <summary>
    /// Returns the gate associated with the connection, creating it on first use.
    /// All callers observing the same connection instance receive the same gate instance.
    /// </summary>
    /// <param name="connection">The shared gateway connection that scopes the gate.</param>
    /// <returns>The connection-scoped turn gate.</returns>
    public static ConnectionTurnGate GetOrCreate(IGatewayConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        // WHY Lazy: ConditionalWeakTable.GetValue may invoke the value factory concurrently for the
        // same key; Lazy (ExecutionAndPublication) guarantees exactly one gate instance is published.
        return Gates.GetValue(
            connection,
            _ => new Lazy<ConnectionTurnGate>(() => new ConnectionTurnGate())).Value;
    }
}
