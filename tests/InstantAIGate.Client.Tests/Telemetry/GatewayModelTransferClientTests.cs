namespace InstantAIGate.Client.Tests.Telemetry;

using System;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Telemetry;
using InstantAIGate.Core.Dtos.Status;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Contract tests for the model download progress watch (TZ C3): progress is consumed from the
/// server push without polling, the stream completes on readiness, and abandoning the watch
/// always releases the server-side subscription.
/// WHY THE FIRST STEP ALWAYS PRECEDES A PUSH: the watch registers its status handler and joins
/// the download group lazily on the first enumeration step. Pushing before that step delivers
/// the payload to nobody, which previously made two assertions pass only by scheduling luck.
/// Consuming the initial snapshot first proves the subscription exists, so every later push is
/// observed deterministically.
/// </summary>
public sealed class GatewayModelTransferClientTests
{
    private const string RepoId = "transfer-model";

    private static GatewayStatusDetails Downloading(float percent) => new()
    {
        Status = GatewayOperationalStatus.ModelDownloading,
        ActiveModelId = RepoId,
        ProgressPercentage = percent,
        DownloadedBytes = (long)(percent * 1_000_000),
        TotalBytes = 100_000_000,
        StageDescription = $"Downloading '{RepoId}' ({percent:F1}%)"
    };

    private static GatewayStatusDetails Ready() => new()
    {
        Status = GatewayOperationalStatus.Ready,
        ActiveModelId = RepoId,
        ActiveModelIds = [RepoId],
        ProgressPercentage = 100f
    };

    [Fact]
    public async Task WatchDownloadAsync_YieldsPushedProgressWithoutPolling()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new ModelTransferFixture();
        fixture.InitialStatus = Downloading(0f);
        var client = await fixture.CreateClientAsync(ct);

        var enumerator = client.WatchDownloadAsync(RepoId, ct).GetAsyncEnumerator(ct);
        try
        {
            Assert.True(await enumerator.MoveNextAsync());
            Assert.Equal(0f, enumerator.Current.ProgressPercentage);

            await fixture.PushStatusAsync(Downloading(50f), ct);

            Assert.True(await enumerator.MoveNextAsync());
            Assert.Equal(50f, enumerator.Current.ProgressPercentage);
            Assert.Equal(GatewayOperationalStatus.ModelDownloading, enumerator.Current.Status);
        }
        finally
        {
            await enumerator.DisposeAsync();
        }
    }

    [Fact]
    public async Task WatchDownloadAsync_CompletesWhenModelReady()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new ModelTransferFixture();
        fixture.InitialStatus = Downloading(0f);
        var client = await fixture.CreateClientAsync(ct);

        var enumerator = client.WatchDownloadAsync(RepoId, ct).GetAsyncEnumerator(ct);
        try
        {
            Assert.True(await enumerator.MoveNextAsync());

            await fixture.PushStatusAsync(Ready(), ct);

            Assert.True(await enumerator.MoveNextAsync());
            Assert.Equal(GatewayOperationalStatus.Ready, enumerator.Current.Status);
            Assert.False(await enumerator.MoveNextAsync());
        }
        finally
        {
            await enumerator.DisposeAsync();
        }
    }

    [Fact]
    public async Task WatchDownloadAsync_AlreadyReady_CompletesImmediately()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new ModelTransferFixture();
        fixture.InitialStatus = Ready();
        var client = await fixture.CreateClientAsync(ct);

        var enumerator = client.WatchDownloadAsync(RepoId, ct).GetAsyncEnumerator(ct);
        try
        {
            Assert.True(await enumerator.MoveNextAsync());
            Assert.Equal(GatewayOperationalStatus.Ready, enumerator.Current.Status);
            Assert.False(await enumerator.MoveNextAsync());
        }
        finally
        {
            await enumerator.DisposeAsync();
        }
    }

    [Fact]
    public async Task WatchDownloadAsync_CancellationUnsubscribesServerSide()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new ModelTransferFixture();
        fixture.InitialStatus = Downloading(0f);
        var client = await fixture.CreateClientAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var enumerator = client.WatchDownloadAsync(RepoId, cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(1, fixture.SubscriptionCount);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await enumerator.MoveNextAsync());
        await enumerator.DisposeAsync();

        Assert.Equal(0, fixture.SubscriptionCount);
    }

    [Fact]
    public async Task WatchDownloadAsync_DisposalUnsubscribesServerSide()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new ModelTransferFixture();
        fixture.InitialStatus = Downloading(0f);
        var client = await fixture.CreateClientAsync(ct);

        var enumerator = client.WatchDownloadAsync(RepoId, ct).GetAsyncEnumerator(ct);
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(1, fixture.SubscriptionCount);

        await enumerator.DisposeAsync();

        Assert.Equal(0, fixture.SubscriptionCount);
    }

    [Fact]
    public async Task WatchDownloadAsync_EmptyRepoId_ThrowsArgumentException()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new ModelTransferFixture();
        var client = await fixture.CreateClientAsync(ct);

        var enumerator = client.WatchDownloadAsync(string.Empty, ct).GetAsyncEnumerator(ct);
        await Assert.ThrowsAsync<ArgumentException>(async () => await enumerator.MoveNextAsync());
    }

    [Fact]
    public void Constructor_NullConnection_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(
            () => new GatewayModelTransferClient(null!, NullLogger<GatewayModelTransferClient>.Instance));
    }
}
