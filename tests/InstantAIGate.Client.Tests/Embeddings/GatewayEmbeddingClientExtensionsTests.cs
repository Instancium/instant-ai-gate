namespace InstantAIGate.Client.Tests.Embeddings;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Embeddings;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Exceptions;
using Microsoft.AspNetCore.SignalR;

/// <summary>
/// Contract tests for bounded-parallel embedding batches (TZ C5): input order is preserved,
/// concurrency never exceeds the configured window, capacity rejections are retried, and progress
/// reaches the batch total.
/// WHY CONCURRENCY INSTEAD OF WALL-CLOCK: the DoD asks for a throughput gain, but timing assertions
/// flake on loaded machines. Observing the peak number of simultaneous in-flight calls proves the
/// overlap deterministically, which is the mechanism that produces the gain.
/// </summary>
public sealed class GatewayEmbeddingClientExtensionsTests
{
    private static List<string> CreateTexts(int count) =>
        Enumerable.Range(0, count).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToList();

    [Fact]
    public async Task EmbedBatchParallelAsync_PreservesInputOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeEmbeddingClient();

        IReadOnlyList<EmbeddingResponse> results = await client.EmbedBatchParallelAsync(
            CreateTexts(24), new EmbeddingBatchOptions(4), null, ct);

        Assert.Equal(24, results.Count);
        for (int i = 0; i < results.Count; i++)
        {
            Assert.Equal(i, results[i].Embedding[0]);
        }
    }

    [Fact]
    public async Task EmbedBatchParallelAsync_OverlapsCallsWithinConfiguredWindow()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeEmbeddingClient { PerCallDelay = TimeSpan.FromMilliseconds(25) };

        await client.EmbedBatchParallelAsync(CreateTexts(12), new EmbeddingBatchOptions(3), null, ct);

        Assert.InRange(client.PeakInFlight, 2, 3);
    }

    [Fact]
    public async Task EmbedBatchParallelAsync_CapacityRejection_IsRetried()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeEmbeddingClient
        {
            FailuresPerChunk = 1,
            Failure = new QueueFullException(4)
        };

        IReadOnlyList<EmbeddingResponse> results = await client.EmbedBatchParallelAsync(
            CreateTexts(6),
            new EmbeddingBatchOptions(2) { RetryBaseDelay = TimeSpan.FromMilliseconds(1) },
            null,
            ct);

        Assert.Equal(6, results.Count);
        Assert.Equal(12, client.CallCount);
    }

    [Fact]
    public async Task EmbedBatchParallelAsync_CapacityWrappedInHubException_IsRetried()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeEmbeddingClient
        {
            FailuresPerChunk = 1,
            Failure = new HubException("Embedding generation failed: Gateway queue is at maximum capacity (4).")
        };

        IReadOnlyList<EmbeddingResponse> results = await client.EmbedBatchParallelAsync(
            CreateTexts(4),
            new EmbeddingBatchOptions(2) { RetryBaseDelay = TimeSpan.FromMilliseconds(1) },
            null,
            ct);

        Assert.Equal(4, results.Count);
        Assert.Equal(8, client.CallCount);
    }

    [Fact]
    public async Task EmbedBatchParallelAsync_RetriesExhausted_SurfacesFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeEmbeddingClient
        {
            FailuresPerChunk = 5,
            Failure = new QueueFullException(4)
        };

        await Assert.ThrowsAsync<QueueFullException>(() => client.EmbedBatchParallelAsync(
            CreateTexts(3),
            new EmbeddingBatchOptions(1) { MaxRetryAttempts = 2, RetryBaseDelay = TimeSpan.FromMilliseconds(1) },
            null,
            ct));
    }

    [Fact]
    public async Task EmbedBatchParallelAsync_ReportsProgressUpToTotal()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeEmbeddingClient();
        var reports = new ConcurrentBag<EmbeddingBatchProgress>();
        var progress = new InlineProgress<EmbeddingBatchProgress>(reports.Add);

        await client.EmbedBatchParallelAsync(CreateTexts(10), new EmbeddingBatchOptions(3), progress, ct);

        Assert.Equal(10, reports.Count);
        Assert.All(reports, r => Assert.Equal(10, r.Total));
        Assert.Equal(10, reports.Max(r => r.Completed));
    }

    [Fact]
    public async Task EmbedBatchParallelAsync_EmptyInput_PerformsNoCalls()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeEmbeddingClient();

        IReadOnlyList<EmbeddingResponse> results = await client.EmbedBatchParallelAsync(
            Array.Empty<string>(), new EmbeddingBatchOptions(4), null, ct);

        Assert.Empty(results);
        Assert.Equal(0, client.CallCount);
    }

    [Fact]
    public async Task EmbedBatchParallelAsync_InvalidConcurrency_ThrowsBeforeAnyCall()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeEmbeddingClient();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.EmbedBatchParallelAsync(
            CreateTexts(2), new EmbeddingBatchOptions(0), null, ct));

        Assert.Equal(0, client.CallCount);
    }

    [Fact]
    public async Task EmbedBatchParallelAsync_NullText_ThrowsArgumentNullException()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeEmbeddingClient();

        await Assert.ThrowsAsync<ArgumentNullException>(() => client.EmbedBatchParallelAsync(
            new[] { "0", null! }, new EmbeddingBatchOptions(2), null, ct));
    }

    [Fact]
    public async Task EmbedBatchParallelAsync_CancelledToken_StopsBatch()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeEmbeddingClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.EmbedBatchParallelAsync(
            CreateTexts(5), new EmbeddingBatchOptions(2), null, cts.Token));
    }

    /// <summary>
    /// Synchronous progress sink. WHY NOT Progress&lt;T&gt;: it posts callbacks asynchronously, so
    /// assertions immediately after the await would race with delivery.
    /// </summary>
    private sealed class InlineProgress<T> : IProgress<T>
    {
        private readonly Action<T> _report;

        public InlineProgress(Action<T> report) => _report = report;

        public void Report(T value) => _report(value);
    }

    /// <summary>
    /// Embedding stub encoding the input index into the vector so order can be asserted, and
    /// tracking peak concurrency plus injectable per-chunk failures.
    /// </summary>
    private sealed class FakeEmbeddingClient : IGatewayEmbeddingClient
    {
        private readonly ConcurrentDictionary<int, int> _attempts = new();
        private readonly object _peakLock = new();
        private int _inFlight;
        private int _callCount;

        public TimeSpan PerCallDelay { get; init; } = TimeSpan.FromMilliseconds(5);

        public int FailuresPerChunk { get; init; }

        public Exception? Failure { get; init; }

        public int PeakInFlight { get; private set; }

        public int CallCount => Volatile.Read(ref _callCount);

        public async Task<EmbeddingResponse> EmbedAsync(
            string text,
            bool normalize = true,
            int? maxTokens = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _callCount);
            int current = Interlocked.Increment(ref _inFlight);
            lock (_peakLock)
            {
                if (current > PeakInFlight)
                {
                    PeakInFlight = current;
                }
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Delay(PerCallDelay, cancellationToken).ConfigureAwait(false);

                int index = int.Parse(text, CultureInfo.InvariantCulture);
                int attempt = _attempts.AddOrUpdate(index, 1, (_, value) => value + 1);
                if (Failure is not null && attempt <= FailuresPerChunk)
                {
                    throw Failure;
                }

                return new EmbeddingResponse(new float[] { index }, 1, 1);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public Task<IReadOnlyList<EmbeddingResponse>> EmbedBatchAsync(
            IReadOnlyList<string> texts,
            bool normalize = true,
            int? maxTokens = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<int> GetDimensionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(1);
    }
}
