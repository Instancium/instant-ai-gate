namespace InstantAIGate.Client.Embeddings;

using System;

/// <summary>
/// Bounded-parallelism settings for batch embedding generation.
/// WHY AN OPTIONS RECORD: the sequential contract on <see cref="IGatewayEmbeddingClient"/> must stay
/// unchanged, so throughput tuning is supplied by the caller through an extension rather than new
/// interface parameters. Concurrency and retry policy come from consumer configuration, never from
/// hardcoded SDK limits.
/// </summary>
/// <param name="MaxConcurrency">Maximum number of in-flight embedding requests. Must be at least 1.</param>
/// <param name="Normalize">Whether each returned vector is L2-normalized by the gateway.</param>
/// <param name="MaxTokens">Optional truncation limit forwarded to the gateway.</param>
public sealed record EmbeddingBatchOptions(int MaxConcurrency, bool Normalize = true, int? MaxTokens = null)
{
    /// <summary>
    /// Gets the maximum attempts per chunk when the gateway reports queue capacity exhaustion.
    /// WHY RETRY: the inference queue rejects overflow instead of buffering it, so a bounded batch
    /// must back off and retry rather than fail the entire run on a transient rejection.
    /// </summary>
    public int MaxRetryAttempts { get; init; } = 3;

    /// <summary>
    /// Gets the base delay for exponential backoff between capacity retries.
    /// </summary>
    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Validates the tuning values so a misconfigured batch fails fast before issuing any request.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when concurrency or attempt count is below one, the backoff delay is negative,
    /// or a supplied token limit is non-positive.
    /// </exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxConcurrency, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxRetryAttempts, 1);

        if (RetryBaseDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(RetryBaseDelay), RetryBaseDelay, "Retry base delay must not be negative.");
        }

        if (MaxTokens is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxTokens), MaxTokens, "MaxTokens must be positive when specified.");
        }
    }
}
