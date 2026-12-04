namespace InstantAIGate.Client.Tests.Transport;

using InstantAIGate.Client.Chat;
using InstantAIGate.Client.Configuration;
using InstantAIGate.Client.Context;
using InstantAIGate.Client.Transport;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Status;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Test-controlled server behavior shared by all hub invocations of a single fixture.
/// WHY A SINGLETON SCRIPT: SignalR creates a fresh hub instance per invocation, so per-test
/// behavior must live outside the hub. The prompt handler receives the live hub, giving tests
/// direct typed access to the caller proxy and the connection-aborted token.
/// </summary>
public sealed class StubGatewayScript
{
    private readonly ConcurrentDictionary<string, int> _tokenCounts = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _joins = new();
    private readonly ConcurrentQueue<string> _cancellations = new();

    /// <summary>Gets or sets the operational snapshot returned by readiness gating.</summary>
    public GatewayStatusDetails Status { get; set; } = new()
    {
        Status = GatewayOperationalStatus.Ready,
        ActiveModelId = "stub-model",
        ActiveModelIds = ["stub-model"]
    };

    /// <summary>
    /// Gets or sets the behavior executed for SendPromptDelta: (hub, sessionId, message).
    /// A null handler produces an empty completed turn.
    /// </summary>
    public Func<StubGatewayHub, string, ChatMessage, Task>? PromptHandler { get; set; }

    /// <summary>
    /// Gets or sets the optional behavior executed when CancelGeneration arrives on the stub hub.
    /// </summary>
    public Func<StubGatewayHub, string, Task>? CancelHandler { get; set; }

    /// <summary>
    /// Gets or sets the optional behavior executed when DecodeSessionMessages arrives on the stub hub.
    /// </summary>
    public Func<StubGatewayHub, string, IReadOnlyList<ChatMessage>, Task>? DecodeHandler { get; set; }

    /// <summary>Gets the session identifiers joined so far, in invocation order.</summary>
    public IReadOnlyCollection<string> JoinedSessions => _joins;

    /// <summary>Gets the session identifiers cancelled via CancelGeneration, in invocation order.</summary>
    public IReadOnlyCollection<string> CancelledSessions => _cancellations;

    /// <summary>Records a session join.</summary>
    public void RecordJoin(string sessionId) => _joins.Enqueue(sessionId);

    /// <summary>Records a CancelGeneration invocation.</summary>
    public void RecordCancel(string sessionId) => _cancellations.Enqueue(sessionId);

    /// <summary>Reads the scripted cached token count for a session.</summary>
    public int GetTokenCount(string sessionId) =>
        _tokenCounts.TryGetValue(sessionId, out int count) ? count : 0;

    /// <summary>Writes the scripted cached token count for a session.</summary>
    public void SetTokenCount(string sessionId, int count) => _tokenCounts[sessionId] = count;
}

/// <summary>
/// Hosts <see cref="StubGatewayHub"/> on an in-memory TestServer and hands out real
/// <see cref="GatewayChatClient"/> instances wired to it.
/// WHY LONG POLLING: the SDK must be exercised through a genuine HubConnection (negotiate,
/// message framing, callback dispatch). TestServer.CreateHandler routes that traffic in memory,
/// which the LongPolling transport supports; WebSockets would require a separate socket client.
/// WHY PARALLEL INVOCATIONS = 8: mirrors the production server's SignalR transport setting
/// (ADR-0001 G1/G2) so concurrent streaming sessions and in-flight CancelGeneration RPCs execute
/// in parallel on one connection instead of queuing behind each other.
/// </summary>
public sealed class StreamingGatewayFixture : IAsyncDisposable
{
    private readonly IHost _host;
    private readonly List<HubConnection> _connections = [];
    private TestServer? _server;
    private Task? _startTask;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamingGatewayFixture"/> class and builds
    /// (without starting) the in-memory hub host.
    /// </summary>
    public StreamingGatewayFixture()
    {
        _host = new HostBuilder()
            .ConfigureWebHost(webHost =>
            {
                webHost.UseTestServer();
                webHost.ConfigureServices(services =>
                {
                    services.AddSingleton(Script);
                    services.AddRouting();
                    services.AddSignalR(options =>
                    {
                        options.MaximumParallelInvocationsPerClient = 8;
                    });
                });
                webHost.Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapHub<StubGatewayHub>("/hub/gateway"));
                });
            })
            .Build();
    }

    /// <summary>Gets the behavior script controlling this fixture's hub.</summary>
    public StubGatewayScript Script { get; } = new();

    /// <summary>
    /// Creates a chat client backed by a dedicated started, in-memory gateway connection.
    /// The connection lifetime is owned by the fixture; dispose the client to release its session.
    /// </summary>
    /// <param name="strategy">The KV-cache context strategy under test.</param>
    /// <param name="cancellationToken">A token to cancel host and connection startup.</param>
    /// <returns>A connected <see cref="GatewayChatClient"/>.</returns>
    public async Task<GatewayChatClient> CreateChatClientAsync(
        IChatContextStrategy strategy,
        CancellationToken cancellationToken = default)
    {
        IGatewayConnection connection = await CreateSharedConnectionAsync(cancellationToken).ConfigureAwait(false);
        return CreateChatClientOn(connection, strategy);
    }

    /// <summary>
    /// Creates a started, in-memory gateway connection that can be multiplexed by several chat
    /// clients, enabling concurrent multi-session streaming and cancellation tests.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel host and connection startup.</param>
    /// <returns>A connected <see cref="IGatewayConnection"/> owned by the fixture.</returns>
    public async Task<IGatewayConnection> CreateSharedConnectionAsync(CancellationToken cancellationToken = default)
    {
        TestServer server = await GetStartedServerAsync(cancellationToken).ConfigureAwait(false);
        var options = new GatewayOptions
        {
            BaseUrl = "http://localhost",
            HubPath = "/hub/gateway",
            ApiKey = "stub-api-key",
            ClientId = "stream-test"
        };
        HubConnection connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, "/hub/gateway"), httpOptions =>
            {
                httpOptions.HttpMessageHandlerFactory = _ => server.CreateHandler();
                httpOptions.Transports = HttpTransportType.LongPolling;
            })
            .Build();
        await connection.StartAsync(cancellationToken).ConfigureAwait(false);
        _connections.Add(connection);
        return new StubGatewayConnection(connection, options);
    }

    /// <summary>
    /// Creates a chat client on a caller-supplied connection without starting a new transport.
    /// </summary>
    /// <param name="connection">The shared gateway connection to multiplex.</param>
    /// <param name="strategy">The KV-cache context strategy under test.</param>
    /// <returns>A <see cref="GatewayChatClient"/> bound to <paramref name="connection"/>.</returns>
    public GatewayChatClient CreateChatClientOn(IGatewayConnection connection, IChatContextStrategy strategy)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(strategy);
        return new GatewayChatClient(connection, strategy, NullLogger<GatewayChatClient>.Instance);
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
    private sealed class StubGatewayConnection : IGatewayConnection
    {
        private readonly HubConnection _hub;

        public StubGatewayConnection(HubConnection hub, GatewayOptions options)
        {
            _hub = hub;
            Options = options;
        }

        public GatewayOptions Options { get; }

        public Task<HubConnection> GetConnectedHubAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_hub);

        public async Task EnsureReadyAsync(CancellationToken cancellationToken = default)
        {
            var status = await _hub.InvokeAsync<GatewayStatusDetails>(
                GatewayHubMethods.GetGatewayStatus,
                cancellationToken).ConfigureAwait(false);
            if (status.Status != GatewayOperationalStatus.Ready)
            {
                throw new InvalidOperationException(
                    $"InstantAIGate is not ready for inference. Current status: {status.Status}.");
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

