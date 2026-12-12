namespace InstantAIGate.Client.Transport;

using System;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Configuration;
using Microsoft.AspNetCore.SignalR.Client;

/// <summary>
/// Non-owning <see cref="IGatewayConnection"/> decorator that multiplexes a different target
/// <see cref="GatewayOptions.LlmRepoId"/> or <see cref="GatewayOptions.EmbeddingRepoId"/> over
/// an existing shared SignalR hub connection.
/// WHY: capability clients read target repo IDs from <see cref="IGatewayConnection.Options"/>.
/// Wrapping the shared connection lets callers route sessions to distinct loaded models without
/// opening extra SignalR sockets, and <see cref="DisposeAsync"/> leaves the underlying shared
/// connection intact.
/// </summary>
public sealed class ScopedModelGatewayConnection : IGatewayConnection
{
    private readonly IGatewayConnection _inner;

    /// <summary>
    /// Initializes a new instance of the <see cref="ScopedModelGatewayConnection"/> class.
    /// </summary>
    /// <param name="inner">The shared underlying gateway connection (not disposed by this wrapper).</param>
    /// <param name="llmRepoId">Optional LLM repository override, or <c>null</c> to inherit.</param>
    /// <param name="embeddingRepoId">Optional embedding repository override, or <c>null</c> to inherit.</param>
    public ScopedModelGatewayConnection(
        IGatewayConnection inner,
        string? llmRepoId = null,
        string? embeddingRepoId = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        Options = GatewayOptionsCloner.Clone(inner.Options, llmRepoId, embeddingRepoId);
    }

    /// <inheritdoc />
    public GatewayOptions Options { get; }

    /// <inheritdoc />
    public Task<HubConnection> GetConnectedHubAsync(CancellationToken cancellationToken = default) =>
        _inner.GetConnectedHubAsync(cancellationToken);

    /// <inheritdoc />
    public Task EnsureReadyAsync(CancellationToken cancellationToken = default) =>
        _inner.EnsureReadyAsync(cancellationToken);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}