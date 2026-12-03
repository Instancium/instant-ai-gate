namespace InstantAIGate.Client.Telemetry;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using InstantAIGate.Client.Transport;
using InstantAIGate.Core.Dtos.Status;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

/// <summary>
/// SignalR-backed <see cref="IModelTransferClient"/> consuming the gateway's status broadcast.
/// <para>
/// WHY REUSE ReceiveGatewayStatus: download progress is already carried by the operational status
/// push (ProgressPercentage, DownloadedBytes, TotalBytes, BytesPerSecond), so subscribing to it
/// avoids a second progress channel and any polling. The handler filters by the watched repoId and
/// completes the stream once the model is ready or faulted.
/// </para>
/// <para>
/// SUBSCRIPTION LIFECYCLE: the ReceiveGatewayStatus handler and the download-group membership are
/// scoped to a single enumeration and released in its finally block, so an abandoned watch cannot
/// leak a server-side group member or a client handler.
/// </para>
/// </summary>
public sealed class GatewayModelTransferClient : IModelTransferClient
{
    private readonly IGatewayConnection _connection;
    private readonly ILogger<GatewayModelTransferClient> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="GatewayModelTransferClient"/> class.
    /// </summary>
    /// <param name="connection">The shared Data Plane gateway connection.</param>
    /// <param name="logger">The logger for transfer watch diagnostics.</param>
    public GatewayModelTransferClient(
        IGatewayConnection connection,
        ILogger<GatewayModelTransferClient> logger)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(logger);
        _connection = connection;
        _logger = logger;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<GatewayStatusDetails> WatchDownloadAsync(
        string repoId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoId);
        HubConnection hub = await _connection.GetConnectedHubAsync(cancellationToken).ConfigureAwait(false);

        var channel = Channel.CreateUnbounded<GatewayStatusDetails>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        using var subscription = hub.On<GatewayStatusDetails>(
            GatewayHubMethods.ReceiveGatewayStatus,
            status =>
            {
                if (!string.Equals(status.ActiveModelId, repoId, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                channel.Writer.TryWrite(status);
                if (IsTerminalForRepo(status, repoId))
                {
                    channel.Writer.TryComplete();
                }
            });

        Task OnClosed(Exception? error)
        {
            channel.Writer.TryComplete(error);
            return Task.CompletedTask;
        }

        hub.Closed += OnClosed;
        try
        {
            GatewayStatusDetails initial = await hub.InvokeAsync<GatewayStatusDetails>(
                GatewayHubMethods.GetGatewayStatus,
                cancellationToken).ConfigureAwait(false);

            await hub.InvokeAsync(
                GatewayHubMethods.SubscribeToModelDownload,
                repoId,
                cancellationToken).ConfigureAwait(false);

            if (string.Equals(initial.ActiveModelId, repoId, StringComparison.OrdinalIgnoreCase))
            {
                channel.Writer.TryWrite(initial);
                if (IsTerminalForRepo(initial, repoId))
                {
                    channel.Writer.TryComplete();
                }
            }

            await foreach (GatewayStatusDetails status in channel.Reader
                .ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return status;
            }
        }
        finally
        {
            hub.Closed -= OnClosed;
            channel.Writer.TryComplete();
            await UnsubscribeAsync(hub, repoId).ConfigureAwait(false);
        }
    }

    private static bool IsTerminalForRepo(GatewayStatusDetails status, string repoId) =>
        status.Status == GatewayOperationalStatus.Faulted
        || (status.Status == GatewayOperationalStatus.Ready
            && status.ActiveModelIds.Contains(repoId, StringComparer.OrdinalIgnoreCase));

    private async Task UnsubscribeAsync(HubConnection hub, string repoId)
    {
        if (hub.State != HubConnectionState.Connected)
        {
            return;
        }

        try
        {
            await hub.InvokeAsync(
                GatewayHubMethods.UnsubscribeFromModelDownload,
                repoId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // WHY BEST EFFORT: the transport may already be tearing down. The server removes group
            // members on disconnect, so a failed explicit unsubscribe cannot leak a subscription.
            _logger.LogDebug(ex, "Model download unsubscribe did not complete; relying on disconnect cleanup.");
        }
    }
}
