namespace InstantAIGate.Server.Services.Attachments;

using System;

/// <summary>
/// Immutable RAM-staged binary attachment entry.
/// </summary>
/// <param name="AttachmentId">Opaque cryptographically random identifier.</param>
/// <param name="Data">Raw attachment bytes held strictly in managed memory.</param>
/// <param name="MediaType">Normalized MIME media type.</param>
/// <param name="ExpiresAtUtc">UTC expiration boundary.</param>
public sealed record StoredAttachment(
    string AttachmentId,
    byte[] Data,
    string MediaType,
    DateTimeOffset ExpiresAtUtc);

/// <summary>
/// Deterministic rejection reason when staging a binary attachment fails.
/// </summary>
public enum AttachmentStoreFailure
{
    /// <summary>No failure; attachment was stored.</summary>
    None = 0,

    /// <summary>Payload contained zero bytes.</summary>
    EmptyPayload = 1,

    /// <summary>Payload exceeded the configured per-attachment byte ceiling.</summary>
    AttachmentTooLarge = 2,

    /// <summary>Aggregate RAM pool ceiling would be exceeded even after purging expired items.</summary>
    PoolCapacityExceeded = 3
}

/// <summary>
/// Outcome of an attempt to stage a binary payload in <see cref="IAttachmentStore"/>.
/// </summary>
/// <param name="Succeeded"><c>true</c> when staged; otherwise <c>false</c>.</param>
/// <param name="Attachment">Staged attachment metadata when <paramref name="Succeeded"/> is <c>true</c>.</param>
/// <param name="Failure">Machine-readable failure classification when <paramref name="Succeeded"/> is <c>false</c>.</param>
public sealed record AttachmentStoreResult(
    bool Succeeded,
    StoredAttachment? Attachment,
    AttachmentStoreFailure Failure)
{
    /// <summary>Creates a successful staging outcome.</summary>
    public static AttachmentStoreResult Ok(StoredAttachment attachment) =>
        new(true, attachment, AttachmentStoreFailure.None);

    /// <summary>Creates a rejected staging outcome.</summary>
    public static AttachmentStoreResult Fail(AttachmentStoreFailure failure) =>
        new(false, null, failure);
}

/// <summary>
/// Strictly RAM-only staging store for Claim-Check binary attachments with bounded aggregate memory
/// and TTL eviction. Implementations must never write attachment payloads to disk.
/// </summary>
public interface IAttachmentStore
{
    /// <summary>
    /// Gets the current total bytes held by live staged attachments in RAM.
    /// </summary>
    long CurrentTotalBytes { get; }

    /// <summary>
    /// Gets the current number of entries present in the staging dictionary.
    /// </summary>
    int CurrentItemCount { get; }

    /// <summary>
    /// Attempts to stage raw binary bytes in RAM subject to per-item and total pool limits.
    /// </summary>
    /// <param name="data">Raw payload bytes.</param>
    /// <param name="mediaType">MIME media type associated with the payload.</param>
    /// <param name="ttlOverride">Optional custom TTL; defaults to configured <c>DefaultTtl</c>.</param>
    /// <returns>A structured <see cref="AttachmentStoreResult"/> indicating acceptance or rejection.</returns>
    AttachmentStoreResult TryStore(byte[] data, string mediaType, TimeSpan? ttlOverride = null);

    /// <summary>
    /// Attempts to retrieve (and by default atomically consume) a non-expired attachment by ID.
    /// </summary>
    /// <param name="attachmentId">The opaque attachment identifier.</param>
    /// <param name="attachment">The retrieved attachment when found and unexpired; otherwise <c>null</c>.</param>
    /// <returns><c>true</c> if the attachment existed and was unexpired; otherwise <c>false</c>.</returns>
    bool TryConsume(string attachmentId, out StoredAttachment? attachment);

    /// <summary>
    /// Sweeps and evicts all attachments whose TTL has elapsed, reclaiming their RAM quota immediately.
    /// </summary>
    /// <returns>The number of expired attachments removed.</returns>
    int PurgeExpired();
}