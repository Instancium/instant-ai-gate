namespace InstantAIGate.Client.Tests.Telemetry;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Configuration;
using InstantAIGate.Client.Telemetry;
using InstantAIGate.Client.Transport;
using InstantAIGate.Core.Dtos.Status;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Typed push contract for the model transfer stub so payload shapes are compile-checked.
/// </summary>
public interface IStubTransferClient
{
    /// <summary>Delivers one operational status snapshot.</summary>
    Task ReceiveGatewayStatus(GatewayStatusDetails status);
}

/// <summary>
/// Shared scripted state for the transfer stub.
/// WHY STATE AND NOT A SINGLETON HUB: SignalR activates hubs through
/// ActivatorUtilities.CreateInstance, which always constructs a new instance and ignores a
/// registered singleton of the hub type. Registering the hub itself therefore yields a phantom
/// object whose scripted status and subscriber census are never observed. Behavior must live in
/// a separate singleton that the hub receives through constructor injection.
/// </summary>
public sealed class StubModelTransferState
{
    private readonly ConcurrentDictionary<string, byte> _subscribers = new(StringComparer.Ordinal);

    /// <summary>Gets the number of connections currently subscribed to download progress.</summary>
    public int SubscriptionCount => _subscribers.Count;

    /// <summary>Gets or sets the snapshot returned by the status query at subscription time.</summary>
    public GatewayStatusDetails InitialStatus { get; set; } = new()
    {
        Status = GatewayOperationalStatus.ModelDownloading,
        ActiveModelId = "transfer-model",
        ProgressPercentage = 0f,
        StageDescription = "Downloading 'transfer-model'"
    };

    internal void Subscribe(string connectionId) => _subscribers.TryAdd(connectionId, 0);

    internal void Unsubscribe(string connectionId) => _subscribers.TryRemove(connectionId, out _);
}

/// <summary>
/// In-process hub exposing exactly the Data Plane surface the transfer watch invokes:
/// status query, download-group subscription, and the status push. Method names match
/// <c>IGatewayHub</c> so the SDK's nameof-derived constants resolve unchanged.
/// </summary>
public sealed class StubModelTransferHub : Hub<IStubTransferClient>
{
    private readonly StubModelTransferState _state;

    /// <summary>
    /// Initializes a new instance of the <see cref="StubModelTransferHub"/> class.
    /// </summary>
    /// <param name="state">The shared scripted state injected by the test host.</param>
    public StubModelTransferHub(StubModelTransferState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _state = state;
    }

    /// <summary>Returns the scripted operational snapshot.</summary>
    public Task<GatewayStatusDetails> GetGatewayStatus() => Task.FromResult(_state.InitialStatus);

    /// <summary>Subscribes the caller to download progress for a model.</summary>
    public Task SubscribeToModelDownload(string repoId)
    {
        _state.Subscribe(Context.ConnectionId);
        return Groups.AddToGroupAsync(Context.ConnectionId, $"download_{repoId}");
    }

    /// <summary>Unsubscribes the caller from download progress.</summary>
    public Task UnsubscribeFromModelDownload(string repoId)
    {
        _state.Unsubscribe(Context.ConnectionId);
        return Groups.RemoveFromGroupAsync(Context.ConnectionId, $"download_{repoId}");
    }

    /// <inheritdoc />
    public override Task OnDisconnectedAsync(Exception? exception)
    {
        _state.Unsubscribe(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
}

/// <summary>
/// Hosts <see cref="StubModelTransferHub"/> on an in-memory TestServer and produces real
/// <see cref="GatewayModelTransferClient"/> instances wired to it, plus a helper to push status
/// transitions on demand so tests control cadence instead of waiting on a server timer.
/// WHY LONG POLLING: TestServer.CreateHandler routes traffic in memory, which the LongPolling
/// transport supports; WebSockets would require a separate socket client.
/// </summary>
public sealed class ModelTransferFixture : IAsyncDisposable
{
    private readonly IHost _host;
    private readonly List<HubConnection> _connections = [];
    private TestServer? _server;
    private Task? _startTask;

    /// <summary>
    /// Initializes a new instance of the <see cref="ModelTransferFixture"/> class and builds
    /// (without starting) the in-memory host.
    /// </summary>
    public ModelTransferFixture()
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
                    app.UseEndpoints(endpoints => endpoints.MapHub<StubModelTransferHub>("/hub/gateway"));
                });
            })
            .Build();
    }

    /// <summary>Gets the scripted state controlling this fixture's hub.</summary>
    public StubModelTransferState State { get; } = new();

    /// <summary>Gets the number of connections currently subscribed to download progress.</summary>
    public int SubscriptionCount => State.SubscriptionCount;

    /// <summary>Gets or sets the snapshot returned by the status query at subscription time.</summary>
    public GatewayStatusDetails InitialStatus
    {
        get => State.InitialStatus;
        set => State.InitialStatus = value;
    }

    /// <summary>
    /// Creates a transfer client backed by a started, in-memory gateway connection.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel host and connection startup.</param>
    /// <returns>A client owned by the fixture.</returns>
    public async Task<GatewayModelTransferClient> CreateClientAsync(CancellationToken cancellationToken = default)
    {
        TestServer server = await GetStartedServerAsync(cancellationToken).ConfigureAwait(false);
        HubConnection connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, "/hub/gateway"), httpOptions =>
            {
                httpOptions.HttpMessageHandlerFactory = _ => server.CreateHandler();
                httpOptions.Transports = HttpTransportType.LongPolling;
            })
            .Build();

        await connection.StartAsync(cancellationToken).ConfigureAwait(false);
        _connections.Add(connection);

        var options = new GatewayOptions
        {
            BaseUrl = "http://localhost",
            HubPath = "/hub/gateway",
            ApiKey = "stub-api-key",
            ClientId = "transfer-test"
        };

        return new GatewayModelTransferClient(
            new StubTransferConnection(connection, options),
            NullLogger<GatewayModelTransferClient>.Instance);
    }

    /// <summary>
    /// Emits one status transition to all connected clients, standing in for the server's
    /// transition broadcast so tests drive progress deterministically.
    /// CALLERS MUST ESTABLISH THE SUBSCRIPTION FIRST: the watch registers its handler lazily on
    /// the first enumeration step, so a push issued before that step is delivered to nobody.
    /// </summary>
    /// <param name="status">The snapshot to broadcast.</param>
    /// <param name="cancellationToken">A token to cancel host startup.</param>
    public async Task PushStatusAsync(GatewayStatusDetails status, CancellationToken cancellationToken = default)
    {
        TestServer server = await GetStartedServerAsync(cancellationToken).ConfigureAwait(false);
        var hubContext = server.Services.GetRequiredService<IHubContext<StubModelTransferHub, IStubTransferClient>>();
        await hubContext.Clients.All.ReceiveGatewayStatus(status).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        foreach (HubConnection connection in _connections)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }

        _connections.Clear();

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

    /// <summary>
    /// Minimal <see cref="IGatewayConnection"/> over an already-started hub connection.
    /// WHY NOT GatewayConnection: the production transport builds its own HubConnection and cannot
    /// be pointed at TestServer's in-memory handler; readiness gating semantics are preserved here.
    /// </summary>
    private sealed class StubTransferConnection : IGatewayConnection
    {
        private readonly HubConnection _hub;

        public StubTransferConnection(HubConnection hub, GatewayOptions options)
        {
            _hub = hub;
            Options = options;
        }

        public GatewayOptions Options { get; }

        public Task<HubConnection> GetConnectedHubAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_hub);

        public Task EnsureReadyAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
