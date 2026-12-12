namespace InstantAIGate.Client.Telemetry;

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using InstantAIGate.Client.Transport;
using InstantAIGate.Core.Dtos.Status;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

/// <summary>
/// Default SignalR-backed <see cref="IGatewayStatusWatcher"/> consuming <c>ReceiveGatewayStatus</c>
/// over the shared Data Plane connection without polling.
/// </summary>
public sealed class GatewayStatusWatcher : IGatewayStatusWatcher
{
    private readonly IGatewayConnection _connection;
    private readonly ILogger<GatewayStatusWatcher> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="GatewayStatusWatcher"/> class.
    /// </summary>
    /// <param name="connection">The shared Data Plane gateway connection.</param>
    /// <param name="logger">Diagnostics logger.</param>
    public GatewayStatusWatcher(IGatewayConnection connection, ILogger<GatewayStatusWatcher> logger)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(logger);
        _connection = connection;
        _logger = logger;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<GatewayStatusDetails> WatchStatusAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        HubConnection hub = await _connection.GetConnectedHubAsync(cancellationToken).ConfigureAwait(false);
        var channel = Channel.CreateUnbounded<GatewayStatusDetails>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        using IDisposable subscription = hub.On<GatewayStatusDetails>(
            GatewayHubMethods.ReceiveGatewayStatus,
            status =>
            {
                if (status is not null)
                {
                    channel.Writer.TryWrite(status);
                }
            });

        Task OnClosed(Exception? error)
        {
            channel.Writer.TryComplete(
                error ?? new IOException("Gateway SignalR connection closed while watching status."));
            return Task.CompletedTask;
        }

        Task OnReconnected(string? connectionId)
        {
            _ = RefreshSnapshotAfterReconnectAsync(hub, channel.Writer, cancellationToken);
            return Task.CompletedTask;
        }

        hub.Closed += OnClosed;
        hub.Reconnected += OnReconnected;

        try
        {
            GatewayStatusDetails initial = await hub.InvokeAsync<GatewayStatusDetails>(
                GatewayHubMethods.GetGatewayStatus,
                cancellationToken).ConfigureAwait(false);
            channel.Writer.TryWrite(initial);

            await foreach (GatewayStatusDetails snapshot in channel.Reader
                .ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return snapshot;
            }
        }
        finally
        {
            hub.Closed -= OnClosed;
            hub.Reconnected -= OnReconnected;
            channel.Writer.TryComplete();
        }
    }

    private async Task RefreshSnapshotAfterReconnectAsync(
        HubConnection hub,
        ChannelWriter<GatewayStatusDetails> writer,
        CancellationToken cancellationToken)
    {
        try
        {
            GatewayStatusDetails snapshot = await hub.InvokeAsync<GatewayStatusDetails>(
                GatewayHubMethods.GetGatewayStatus,
                cancellationToken).ConfigureAwait(false);
            writer.TryWrite(snapshot);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Failed to refresh gateway status snapshot after reconnect.");
        }
    }
}