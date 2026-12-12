namespace InstantAIGate.Client.Transport;

/// <summary>
/// Factory creating dedicated, caller-owned <see cref="IGatewayConnection"/> instances so
/// benchmark, stress, and isolated multi-tenant workloads can open independent SignalR transports
/// without contending with the shared interactive connection.
/// </summary>
public interface IGatewayConnectionPool
{
    /// <summary>
    /// Creates a new isolated <see cref="IGatewayConnection"/> with its own SignalR transport.
    /// The caller owns disposal of the returned connection.
    /// </summary>
    /// <param name="llmRepoId">Optional target LLM repository override.</param>
    /// <param name="embeddingRepoId">Optional target embedding repository override.</param>
    /// <param name="clientIdSuffix">Optional suffix appended to <c>ClientId</c> for server log correlation.</param>
    /// <returns>A newly constructed, caller-owned <see cref="IGatewayConnection"/>.</returns>
    IGatewayConnection CreateIsolatedConnection(
        string? llmRepoId = null,
        string? embeddingRepoId = null,
        string? clientIdSuffix = null);
}