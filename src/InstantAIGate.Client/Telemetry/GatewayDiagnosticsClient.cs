namespace InstantAIGate.Client.Telemetry;

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using InstantAIGate.Client.Configuration;
using InstantAIGate.Client.Transport;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Status;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// SignalR-backed <see cref="IGatewayDiagnosticsClient"/> for the read-only Admin Plane.
/// <para>
/// WHY A DEDICATED CONNECTION: admin telemetry requires an Admin-role key, while the shared Data
/// Plane connection carries a tenant key. Reusing it would either fail authorization or force every
/// Data Plane consumer to hold an admin credential, so this client owns a separate transport whose
/// lifetime it manages.
/// </para>
/// <para>
/// PUSH SUBSCRIPTION LIFECYCLE: SignalR group membership is bound to a connection, so a reconnect
/// silently drops the telemetry subscription. The watch stream therefore re-subscribes on
/// <c>Reconnected</c> and always unsubscribes when the enumerator ends, so an abandoned stream cannot
/// leak a server-side group member.
/// </para>
/// Control Plane mutations are intentionally not implemented: this client only observes.
/// </summary>
public sealed class GatewayDiagnosticsClient : IGatewayDiagnosticsClient, IAsyncDisposable
{
    private readonly GatewayAdminOptions _options;
    private readonly ILogger<GatewayDiagnosticsClient> _logger;
    private readonly Action<HttpConnectionOptions>? _configureTransport;
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private HubConnection? _hub;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="GatewayDiagnosticsClient"/> class.
    /// </summary>
    /// <param name="options">The validated admin connection options.</param>
    /// <param name="logger">The logger for admin transport diagnostics.</param>
    public GatewayDiagnosticsClient(
        IOptions<GatewayAdminOptions> options,
        ILogger<GatewayDiagnosticsClient> logger)
        : this(options, logger, null)
    {
    }

    /// <summary>
    /// Initializes a new instance with an explicit transport configurator (test seam).
    /// WHY internal: it exposes SignalR transport internals that must not become public API, while
    /// still allowing an in-memory TestServer handler to be injected for deterministic tests.
    /// </summary>
    internal GatewayDiagnosticsClient(
        IOptions<GatewayAdminOptions> options,
        ILogger<GatewayDiagnosticsClient> logger,
        Action<HttpConnectionOptions>? configureTransport)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options.Value ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _logger = logger;
        _configureTransport = configureTransport;
    }

    /// <inheritdoc />
    public async Task<DashboardTelemetrySnapshot> GetDashboardSnapshotAsync(CancellationToken cancellationToken = default)
    {
        HubConnection hub = await GetConnectedHubAsync(cancellationToken).ConfigureAwait(false);
        return await hub.InvokeAsync<DashboardTelemetrySnapshot>(
            GatewayAdminHubMethods.GetDashboardSnapshotAsync,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SessionTelemetryDto>> GetActiveSessionsAsync(CancellationToken cancellationToken = default)
    {
        HubConnection hub = await GetConnectedHubAsync(cancellationToken).ConfigureAwait(false);
        return await hub.InvokeAsync<IReadOnlyList<SessionTelemetryDto>>(
            GatewayAdminHubMethods.GetActiveSessionsAsync,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<InferenceMetrics> GetQueueMetricsAsync(CancellationToken cancellationToken = default)
    {
        HubConnection hub = await GetConnectedHubAsync(cancellationToken).ConfigureAwait(false);
        return await hub.InvokeAsync<InferenceMetrics>(
            GatewayAdminHubMethods.GetQueueMetricsAsync,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<DashboardTelemetrySnapshot> WatchDashboardAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        HubConnection hub = await GetConnectedHubAsync(cancellationToken).ConfigureAwait(false);
        var channel = Channel.CreateUnbounded<DashboardTelemetrySnapshot>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        using var subscription = hub.On<DashboardTelemetrySnapshot>(
            GatewayAdminHubMethods.ReceiveDashboardTelemetry,
            snapshot => channel.Writer.TryWrite(snapshot));

        Task OnClosed(Exception? error)
        {
            channel.Writer.TryComplete(error ?? new IOException(
                "Admin telemetry connection closed while watching the dashboard stream."));
            return Task.CompletedTask;
        }

        Task OnReconnected(string? connectionId)
        {
            _ = ResubscribeAsync(hub, channel.Writer, cancellationToken);
            return Task.CompletedTask;
        }

        hub.Closed += OnClosed;
        hub.Reconnected += OnReconnected;

        try
        {
            await hub.InvokeAsync(
                GatewayAdminHubMethods.SubscribeToDashboardTelemetry,
                cancellationToken).ConfigureAwait(false);

            await foreach (DashboardTelemetrySnapshot snapshot in channel.Reader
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
            await UnsubscribeCoreAsync(hub).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _connectionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_hub is not null)
            {
                await _hub.DisposeAsync().ConfigureAwait(false);
                _hub = null;
            }
        }
        finally
        {
            _connectionLock.Release();
            _connectionLock.Dispose();
        }
    }

    /// <summary>
    /// Restores the telemetry subscription after a reconnect.
    /// WHY REQUIRED: group membership does not survive a new connection id, so without this the
    /// stream would stay open but silent — the exact failure mode push telemetry must not have.
    /// </summary>
    private async Task ResubscribeAsync(
        HubConnection hub,
        ChannelWriter<DashboardTelemetrySnapshot> writer,
        CancellationToken cancellationToken)
    {
        try
        {
            await hub.InvokeAsync(
                GatewayAdminHubMethods.SubscribeToDashboardTelemetry,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to restore the dashboard telemetry subscription after reconnect.");
            writer.TryComplete(new IOException(
                "Dashboard telemetry subscription could not be restored after reconnect.", ex));
        }
    }

    private async Task UnsubscribeCoreAsync(HubConnection hub)
    {
        if (hub.State != HubConnectionState.Connected)
        {
            return;
        }

        try
        {
            await hub.InvokeAsync(GatewayAdminHubMethods.UnsubscribeFromDashboardTelemetry).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // WHY BEST EFFORT: the transport may already be tearing down. The server removes group
            // members on disconnect, so a failed explicit unsubscribe cannot leak a subscription.
            _logger.LogDebug(ex, "Dashboard telemetry unsubscribe did not complete; relying on disconnect cleanup.");
        }
    }

    private async Task<HubConnection> GetConnectedHubAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_hub is { State: HubConnectionState.Connected })
        {
            return _hub;
        }

        await _connectionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _hub ??= BuildHubConnection();

            if (_hub.State == HubConnectionState.Disconnected)
            {
                await _hub.StartAsync(cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("Connected to InstantAIGate admin hub at {HubUrl}.", _options.GetHubUrl());
            }

            return _hub;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private HubConnection BuildHubConnection()
    {
        TimeSpan[] delays = _options.ReconnectDelays.Length > 0
            ? _options.ReconnectDelays
            : [TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];

        return new HubConnectionBuilder()
            .WithUrl(_options.GetHubUrl(), httpOptions =>
            {
                httpOptions.AccessTokenProvider = () => Task.FromResult<string?>(_options.ApiKey);
                _configureTransport?.Invoke(httpOptions);
            })
            .WithAutomaticReconnect(delays)
            .Build();
    }
}
