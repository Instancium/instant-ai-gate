namespace InstantAIGate.Client.Tests.Telemetry;

using InstantAIGate.Client.DependencyInjection;
using InstantAIGate.Client.Telemetry;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Status;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Contract tests for the read-only Admin Plane capability (TZ C2): hardware and session telemetry
/// are surfaced, the watch stream consumes the server broadcast without extra RPCs, and abandoning
/// the stream always releases the server-side subscription. Opt-in isolation is asserted so Data
/// Plane consumers never receive an admin credential requirement.
/// <para>
/// WHY AWAIT USING ON THE PROVIDER: the diagnostics client owns a SignalR transport and therefore
/// implements only <see cref="IAsyncDisposable"/>, exactly like the Data Plane connection.
/// A synchronous ServiceProvider.Dispose throws for async-only singletons, so the container must
/// be released asynchronously in every registration test.
/// </para>
/// </summary>
public sealed class GatewayDiagnosticsClientTests
{
    private static DashboardTelemetrySnapshot BuildSnapshot(long vramTotalBytes = 8_000_000_000) => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        GatewayStatus = new GatewayStatusDetails
        {
            Status = GatewayOperationalStatus.Ready,
            ActiveModelId = "stub-model"
        },
        InferenceMetrics = new InferenceMetrics(1, 0) { MaxQueueSize = 64 },
        Hardware = new HardwareMetricsDto
        {
            VramTotalBytes = vramTotalBytes,
            VramUsedBytes = 4_000_000_000,
            ProcessRamBytes = 2_000_000_000,
            SystemTotalRamBytes = 32_000_000_000,
            GpuProviderName = "Stub GPU"
        },
        Models = [],
        Sessions =
        [
            new SessionTelemetryDto
            {
                SessionId = "s-1",
                RepoId = "stub-model",
                State = SessionStateType.Generating,
                PastTokens = 256,
                MaxContextTokens = 4096,
                PromptTps = 120.5,
                EvalTps = 42.5
            }
        ]
    };

    [Fact]
    public async Task GetDashboardSnapshotAsync_SurfacesHardwareAndSessionTelemetry()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new AdminDiagnosticsFixture();
        fixture.State.Snapshot = BuildSnapshot(12_000_000_000);
        var client = await fixture.CreateClientAsync(ct);

        DashboardTelemetrySnapshot snapshot = await client.GetDashboardSnapshotAsync(ct);

        Assert.Equal(12_000_000_000, snapshot.Hardware.VramTotalBytes);
        Assert.Equal(32_000_000_000, snapshot.Hardware.SystemTotalRamBytes);
        Assert.Single(snapshot.Sessions);
        Assert.Equal(42.5, snapshot.Sessions[0].EvalTps);
    }

    [Fact]
    public async Task GetActiveSessionsAsync_ReturnsServerSessionTelemetry()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new AdminDiagnosticsFixture();
        fixture.State.Sessions = BuildSnapshot().Sessions;
        var client = await fixture.CreateClientAsync(ct);

        IReadOnlyList<SessionTelemetryDto> sessions = await client.GetActiveSessionsAsync(ct);

        Assert.Single(sessions);
        Assert.Equal("s-1", sessions[0].SessionId);
        Assert.Equal(256, sessions[0].PastTokens);
    }

    [Fact]
    public async Task GetQueueMetricsAsync_ReturnsServerQueueTelemetry()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new AdminDiagnosticsFixture();
        fixture.State.Metrics = new InferenceMetrics(2, 3) { MaxQueueSize = 77 };
        var client = await fixture.CreateClientAsync(ct);

        InferenceMetrics metrics = await client.GetQueueMetricsAsync(ct);

        Assert.Equal(2, metrics.ActiveLeases);
        Assert.Equal(3, metrics.PendingRequests);
        Assert.Equal(77, metrics.MaxQueueSize);
    }

    [Fact]
    public async Task WatchDashboardAsync_YieldsImmediateSnapshotThenBroadcastTicks()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new AdminDiagnosticsFixture();
        fixture.State.Snapshot = BuildSnapshot();
        var client = await fixture.CreateClientAsync(ct);

        var enumerator = client.WatchDashboardAsync(ct).GetAsyncEnumerator(ct);
        try
        {
            Assert.True(await enumerator.MoveNextAsync());
            Assert.Equal(8_000_000_000, enumerator.Current.Hardware.VramTotalBytes);

            await fixture.PushSnapshotAsync(BuildSnapshot(9_000_000_000), ct);

            Assert.True(await enumerator.MoveNextAsync());
            Assert.Equal(9_000_000_000, enumerator.Current.Hardware.VramTotalBytes);
        }
        finally
        {
            await enumerator.DisposeAsync();
        }
    }

    [Fact]
    public async Task WatchDashboardAsync_DisposalUnsubscribesServerSide()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new AdminDiagnosticsFixture();
        var client = await fixture.CreateClientAsync(ct);

        var enumerator = client.WatchDashboardAsync(ct).GetAsyncEnumerator(ct);
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(1, fixture.State.SubscriberCount);

        await enumerator.DisposeAsync();

        Assert.Equal(0, fixture.State.SubscriberCount);
    }

    [Fact]
    public async Task WatchDashboardAsync_CancellationUnsubscribesServerSide()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new AdminDiagnosticsFixture();
        var client = await fixture.CreateClientAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var enumerator = client.WatchDashboardAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(1, fixture.State.SubscriberCount);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await enumerator.MoveNextAsync());
        await enumerator.DisposeAsync();

        Assert.Equal(0, fixture.State.SubscriberCount);
    }

    [Fact]
    public async Task AddInstantAIGateDiagnostics_RegistersDiagnosticsClient()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInstantAIGateDiagnostics(options =>
        {
            options.BaseUrl = "http://localhost:5000";
            options.AdminHubPath = "/hub/gateway";
            options.ApiKey = "admin-key";
        });

        await using ServiceProvider provider = services.BuildServiceProvider();

        Assert.IsType<GatewayDiagnosticsClient>(provider.GetRequiredService<IGatewayDiagnosticsClient>());
    }

    [Fact]
    public async Task AddInstantAIGateDiagnostics_MissingApiKey_FailsFastOnResolution()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInstantAIGateDiagnostics(options =>
        {
            options.BaseUrl = "http://localhost:5000";
            options.AdminHubPath = "/hub/gateway";
        });

        await using ServiceProvider provider = services.BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IGatewayDiagnosticsClient>());
    }

    [Fact]
    public async Task AddInstantAIGateClient_DoesNotRegisterDiagnostics()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInstantAIGateClient(options =>
        {
            options.BaseUrl = "http://localhost:5000";
            options.ApiKey = "tenant-key";
        });

        await using ServiceProvider provider = services.BuildServiceProvider();

        Assert.Null(provider.GetService<IGatewayDiagnosticsClient>());
    }
}
