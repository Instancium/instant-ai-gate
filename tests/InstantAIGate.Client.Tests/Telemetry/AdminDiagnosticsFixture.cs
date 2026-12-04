namespace InstantAIGate.Client.Tests.Telemetry;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Configuration;
using InstantAIGate.Client.Telemetry;
using InstantAIGate.Core.Dtos.Status;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

/// <summary>
/// Hosts <see cref="StubAdminHub"/> on an in-memory TestServer and produces real
/// <see cref="GatewayDiagnosticsClient"/> instances wired to it.
/// WHY LONG POLLING: TestServer.CreateHandler routes traffic in memory, which the LongPolling
/// transport supports; WebSockets would require a separate socket client.
/// </summary>
public sealed class AdminDiagnosticsFixture : IAsyncDisposable
{
    private readonly IHost _host;
    private readonly List<GatewayDiagnosticsClient> _clients = [];
    private TestServer? _server;
    private Task? _startTask;

    /// <summary>
    /// Initializes a new instance of the <see cref="AdminDiagnosticsFixture"/> class and builds
    /// (without starting) the in-memory admin host.
    /// </summary>
    public AdminDiagnosticsFixture()
    {
        _host = new HostBuilder()
            .ConfigureWebHost(webHost =>
            {
                webHost.UseTestServer();
                webHost.ConfigureServices(services =>
                {
                    services.AddSingleton(State);
                    services.AddRouting();
                    services.AddSignalR();
                });
                webHost.Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapHub<StubAdminHub>("/hub/gateway"));
                });
            })
            .Build();
    }

    /// <summary>Gets the scripted admin state controlling this fixture's hub.</summary>
    public StubAdminState State { get; } = new();

    /// <summary>
    /// Creates a diagnostics client whose transport is routed into the in-memory host.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel host startup.</param>
    /// <returns>A client owned by the fixture.</returns>
    public async Task<GatewayDiagnosticsClient> CreateClientAsync(CancellationToken cancellationToken = default)
    {
        TestServer server = await GetStartedServerAsync(cancellationToken).ConfigureAwait(false);
        var options = Options.Create(new GatewayAdminOptions
        {
            BaseUrl = "http://localhost",
            AdminHubPath = "/hub/gateway",
            ApiKey = "stub-admin-key"
        });

        var client = new GatewayDiagnosticsClient(
            options,
            NullLogger<GatewayDiagnosticsClient>.Instance,
            httpOptions =>
            {
                httpOptions.HttpMessageHandlerFactory = _ => server.CreateHandler();
                httpOptions.Transports = HttpTransportType.LongPolling;
            });

        _clients.Add(client);
        return client;
    }

    /// <summary>
    /// Emits one telemetry tick to subscribed connections, standing in for the server's periodic
    /// broadcaster so tests control cadence instead of waiting on a timer.
    /// </summary>
    /// <param name="snapshot">The snapshot to broadcast.</param>
    /// <param name="cancellationToken">A token to cancel host startup.</param>
    public async Task PushSnapshotAsync(DashboardTelemetrySnapshot snapshot, CancellationToken cancellationToken = default)
    {
        TestServer server = await GetStartedServerAsync(cancellationToken).ConfigureAwait(false);
        var hubContext = server.Services.GetRequiredService<IHubContext<StubAdminHub, IStubAdminClient>>();
        await hubContext.Clients.Group(StubAdminHub.TelemetryGroupName)
            .ReceiveDashboardTelemetry(snapshot).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        foreach (GatewayDiagnosticsClient client in _clients)
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }

        _clients.Clear();

        if (_startTask is not null)
        {
            try
            {
                using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _host.StopAsync(stopCts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        _host.Dispose();
    }

    private async Task<TestServer> GetStartedServerAsync(CancellationToken cancellationToken)
    {
        if (_server is not null)
        {
            return _server;
        }

        await (_startTask ??= _host.StartAsync(cancellationToken)).ConfigureAwait(false);
        _server = _host.GetTestServer();
        return _server;
    }
}
