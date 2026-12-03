namespace InstantAIGate.Client.Embeddings;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Transport;
using InstantAIGate.Core.Dtos.Inference;

/// <summary>
/// Throughput extensions over <see cref="IGatewayEmbeddingClient"/> that keep the published
/// interface untouched.
/// WHY BOUNDED PARALLELISM: the sequential batch pays one network round-trip per chunk, while an
/// unbounded fan-out overflows the gateway inference queue. A caller-configured concurrency window
/// overlaps latency without exceeding server capacity, and capacity rejections are retried with
/// backoff instead of aborting the batch.
/// ORDER GUARANTEE: results are written by input index, so completion order never affects the
/// returned sequence — the same contract as the sequential method.
/// </summary>
public static class GatewayEmbeddingClientExtensions
{
    /// <summary>
    /// Generates embeddings for a batch with bounded parallelism, optional progress reporting,
    /// and retry on transient queue capacity exhaustion.
    /// </summary>
    /// <param name="client">The embedding capability client.</param>
    /// <param name="texts">Ordered input texts; must not contain null entries.</param>
    /// <param name="options">Concurrency, normalization, truncation, and retry settings.</param>
    /// <param name="progress">Optional sink receiving completion counts.</param>
    /// <param name="cancellationToken">A token to cancel the batch.</param>
    /// <returns>Embeddings in the same order as <paramref name="texts"/>.</returns>
    public static async Task<IReadOnlyList<EmbeddingResponse>> EmbedBatchParallelAsync(
        this IGatewayEmbeddingClient client,
        IReadOnlyList<string> texts,
        EmbeddingBatchOptions options,
        IProgress<EmbeddingBatchProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(texts);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        if (texts.Count == 0)
        {
            return Array.Empty<EmbeddingResponse>();
        }

        for (int i = 0; i < texts.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(texts[i], nameof(texts));
        }

        var results = new EmbeddingResponse[texts.Count];
        int completed = 0;
        using var throttle = new SemaphoreSlim(options.MaxConcurrency, options.MaxConcurrency);

        var tasks = new Task[texts.Count];
        for (int i = 0; i < texts.Count; i++)
        {
            int index = i;
            tasks[i] = ProcessChunkAsync(index);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results;

        async Task ProcessChunkAsync(int index)
        {
            await throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                results[index] = await EmbedWithCapacityRetryAsync(
                    client, texts[index], options, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                throttle.Release();
            }

            // WHY OUTSIDE THE WINDOW: progress must not hold a concurrency slot, otherwise a slow
            // consumer callback would throttle throughput.
            int done = Interlocked.Increment(ref completed);
            progress?.Report(new EmbeddingBatchProgress(done, texts.Count));
        }
    }

    private static async Task<EmbeddingResponse> EmbedWithCapacityRetryAsync(
        IGatewayEmbeddingClient client,
        string text,
        EmbeddingBatchOptions options,
        CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await client.EmbedAsync(
                    text, options.Normalize, options.MaxTokens, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < options.MaxRetryAttempts
                && GatewayErrorClassifier.IsTransientCapacityError(ex))
            {
                TimeSpan delay = options.RetryBaseDelay * Math.Pow(2, attempt - 1);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
