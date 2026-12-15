namespace InstantAIGate.Core.Interfaces.Inference;

using System;

/// <summary>
/// Compatibility fingerprint binding a serialized native KV-cache sequence state to the exact
/// model and hardware context layout that produced it.
/// WHY: restoring raw llama.cpp sequence state bytes into a context with a different model,
/// context size, KV quantization, or FlashAttention mode can corrupt native memory or crash
/// the process; strict fingerprint matching prevents unsafe restores.
/// </summary>
/// <param name="RepoId">Model repository identifier that produced the KV-cache state.</param>
/// <param name="ContextSize">Configured native context window (<c>n_ctx</c>).</param>
/// <param name="KvCacheQuantization">Configured KV-cache quantization format (for example, <c>Q8_0</c> or <c>F16</c>).</param>
/// <param name="FlashAttention">Whether FlashAttention was enabled on the originating context.</param>
public sealed record KvCacheSnapshotFingerprint(
    string RepoId,
    int ContextSize,
    string KvCacheQuantization,
    bool FlashAttention)
{
    /// <summary>
    /// Determines whether another fingerprint is binary-compatible for restoring the same native
    /// sequence state without re-prefilling.
    /// </summary>
    public bool Matches(KvCacheSnapshotFingerprint? other)
    {
        if (other is null)
        {
            return false;
        }

        return ContextSize == other.ContextSize
            && FlashAttention == other.FlashAttention
            && string.Equals(RepoId, other.RepoId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                KvCacheQuantization ?? string.Empty,
                other.KvCacheQuantization ?? string.Empty,
                StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Immutable RAM-resident snapshot of a hibernated session's KV-cache state and tracked token ledger.
/// </summary>
/// <param name="SessionId">Owning gateway session identifier.</param>
/// <param name="Fingerprint">Model and context compatibility fingerprint.</param>
/// <param name="StateBytes">Raw native sequence state bytes exported from the backend.</param>
/// <param name="PastTokens">Authoritative cached token position at hibernation time.</param>
/// <param name="TokenSequence">Tracked token sequence aligned with <paramref name="PastTokens"/>.</param>
/// <param name="CreatedAtUtc">UTC timestamp when the snapshot was stored.</param>
/// <param name="ExpiresAtUtc">UTC timestamp after which the snapshot becomes eligible for eviction.</param>
public sealed record KvCacheSnapshot(
    string SessionId,
    KvCacheSnapshotFingerprint Fingerprint,
    byte[] StateBytes,
    int PastTokens,
    int[] TokenSequence,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc)
{
    /// <summary>
    /// Gets the size of the serialized native state buffer in bytes.
    /// </summary>
    public long ByteLength => StateBytes.LongLength;
}

/// <summary>
/// Deterministic rejection reason when hibernating a KV-cache snapshot into RAM fails.
/// </summary>
public enum KvCacheSnapshotStoreFailure
{
    None = 0,
    Disabled = 1,
    EmptyPayload = 2,
    SnapshotTooLarge = 3,
    PoolCapacityExceeded = 4
}

/// <summary>
/// Outcome of an attempt to store a hibernated KV-cache snapshot in bounded host RAM.
/// </summary>
/// <param name="Succeeded">Whether the snapshot was accepted into the RAM pool.</param>
/// <param name="Failure">Deterministic rejection reason when <paramref name="Succeeded"/> is <c>false</c>.</param>
/// <param name="EvictedCount">Number of older LRU snapshots evicted to make room for this entry.</param>
public sealed record KvCacheSnapshotStoreResult(
    bool Succeeded,
    KvCacheSnapshotStoreFailure Failure,
    int EvictedCount = 0)
{
    /// <summary>
    /// Creates a successful storage outcome.
    /// </summary>
    public static KvCacheSnapshotStoreResult Ok(int evictedCount = 0) =>
        new(true, KvCacheSnapshotStoreFailure.None, evictedCount);

    /// <summary>
    /// Creates a rejected storage outcome.
    /// </summary>
    public static KvCacheSnapshotStoreResult Fail(KvCacheSnapshotStoreFailure failure) =>
        new(false, failure, 0);
}

/// <summary>
/// Bounded, RAM-only LRU + TTL store for hibernated session KV-cache states.
/// WHY: decouples conversational memory retention from scarce GPU VRAM slots (such as 8 GB GPUs
/// with <c>MaxContexts = 1</c>) while guaranteeing hard host RAM bounds and deterministic eviction.
/// </summary>
public interface IKvCacheSnapshotStore
{
    /// <summary>
    /// Gets a value indicating whether RAM hibernation is enabled by configuration.
    /// </summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Gets the hard per-snapshot ceiling in bytes enforced before allocating export buffers.
    /// </summary>
    long MaxSnapshotBytes { get; }

    /// <summary>
    /// Gets the aggregate RAM currently occupied by all stored KV-cache state buffers in bytes.
    /// </summary>
    long CurrentTotalBytes { get; }

    /// <summary>
    /// Gets the number of session snapshots currently held in RAM.
    /// </summary>
    int CurrentItemCount { get; }

    /// <summary>
    /// Stores or replaces a hibernated session snapshot in RAM, evicting expired or least-recently-used
    /// entries as needed to stay strictly within configured memory and count ceilings.
    /// </summary>
    KvCacheSnapshotStoreResult TryStore(
        string sessionId,
        KvCacheSnapshotFingerprint fingerprint,
        byte[] stateBytes,
        int pastTokens,
        int[] tokenSequence);

    /// <summary>
    /// Atomically retrieves and removes the stored snapshot for <paramref name="sessionId"/> if it has
    /// not expired and matches <paramref name="expectedFingerprint"/>. Expired or incompatible entries
    /// are discarded immediately to reclaim RAM.
    /// </summary>
    bool TryTake(
        string sessionId,
        KvCacheSnapshotFingerprint expectedFingerprint,
        out KvCacheSnapshot? snapshot);

    /// <summary>
    /// Reads token accounting metadata for a live, compatible hibernated snapshot without consuming
    /// or copying its native state bytes.
    /// WHY: allows <c>JoinSession</c> and <c>GetSessionTokenCount</c> after a client reconnect to
    /// verify retained context length without eagerly consuming a VRAM slot until inference starts.
    /// </summary>
    bool TryPeekMetadata(
        string sessionId,
        KvCacheSnapshotFingerprint expectedFingerprint,
        out int pastTokens,
        out int[] tokenSequence);

    /// <summary>
    /// Checks whether a live, non-expired snapshot currently exists for <paramref name="sessionId"/>.
    /// </summary>
    bool Contains(string sessionId);

    /// <summary>
    /// Removes the stored snapshot for <paramref name="sessionId"/> if present, reclaiming its RAM immediately.
    /// </summary>
    bool TryRemove(string sessionId);

    /// <summary>
    /// Removes all stored snapshots belonging to <paramref name="repoId"/> (invoked on model unload/swap
    /// so stale weights' KV-cache states never linger in host RAM).
    /// </summary>
    int RemoveByRepoId(string repoId);

    /// <summary>
    /// Sweeps and evicts all snapshots whose TTL has elapsed, reclaiming their RAM quota immediately.
    /// </summary>
    int PurgeExpired();

    /// <summary>
    /// Evicts all stored snapshots and resets aggregate byte accounting to zero.
    /// </summary>
    void Clear();
}