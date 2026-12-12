namespace InstantAIGate.Server.Services.Attachments;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;
using InstantAIGate.Server.Configuration;
using Microsoft.Extensions.Options;

/// <summary>
/// Thread-safe, strictly RAM-only <see cref="IAttachmentStore"/> enforcing hard per-item and
/// aggregate memory budgets with automatic TTL expiration and zero disk I/O.
/// </summary>
public sealed class InMemoryAttachmentStore : IAttachmentStore
{
    private const int AttachmentIdHexLength = 32;
    private const string DefaultMediaType = "application/octet-stream";

    private readonly AttachmentStorageOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, StoredAttachment> _entries = new(StringComparer.Ordinal);
    private long _totalBytes;

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryAttachmentStore"/> class.
    /// </summary>
    /// <param name="options">Validated RAM attachment storage configuration.</param>
    /// <param name="timeProvider">Clock abstraction enabling deterministic TTL unit testing.</param>
    public InMemoryAttachmentStore(
        IOptions<AttachmentStorageOptions> options,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public long CurrentTotalBytes => Volatile.Read(ref _totalBytes);

    /// <inheritdoc />
    public int CurrentItemCount => _entries.Count;

    /// <inheritdoc />
    public AttachmentStoreResult TryStore(byte[] data, string mediaType, TimeSpan? ttlOverride = null)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (data.Length == 0)
        {
            return AttachmentStoreResult.Fail(AttachmentStoreFailure.EmptyPayload);
        }

        if (data.Length > _options.MaxAttachmentBytes)
        {
            return AttachmentStoreResult.Fail(AttachmentStoreFailure.AttachmentTooLarge);
        }

        if (!TryReserveCapacity(data.Length))
        {
            PurgeExpired();
            if (!TryReserveCapacity(data.Length))
            {
                return AttachmentStoreResult.Fail(AttachmentStoreFailure.PoolCapacityExceeded);
            }
        }

        TimeSpan effectiveTtl = ttlOverride is { } custom && custom > TimeSpan.Zero
            ? custom
            : _options.DefaultTtl;

        string normalizedMediaType = string.IsNullOrWhiteSpace(mediaType)
            ? DefaultMediaType
            : mediaType.Trim();

        DateTimeOffset expiresAtUtc = _timeProvider.GetUtcNow().Add(effectiveTtl);

        try
        {
            while (true)
            {
                string id = RandomNumberGenerator.GetHexString(AttachmentIdHexLength, lowercase: true);
                var entry = new StoredAttachment(id, data, normalizedMediaType, expiresAtUtc);
                if (_entries.TryAdd(id, entry))
                {
                    return AttachmentStoreResult.Ok(entry);
                }
            }
        }
        catch
        {
            Interlocked.Add(ref _totalBytes, -data.Length);
            throw;
        }
    }

    /// <inheritdoc />
    public bool TryConsume(string attachmentId, out StoredAttachment? attachment)
    {
        attachment = null;
        if (string.IsNullOrWhiteSpace(attachmentId))
        {
            return false;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();

        if (_options.ConsumeOnRead)
        {
            if (!_entries.TryRemove(attachmentId, out StoredAttachment? removed))
            {
                return false;
            }

            Interlocked.Add(ref _totalBytes, -removed.Data.Length);

            if (removed.ExpiresAtUtc <= now)
            {
                return false;
            }

            attachment = removed;
            return true;
        }

        if (!_entries.TryGetValue(attachmentId, out StoredAttachment? existing))
        {
            return false;
        }

        if (existing.ExpiresAtUtc <= now)
        {
            if (_entries.TryRemove(new KeyValuePair<string, StoredAttachment>(attachmentId, existing)))
            {
                Interlocked.Add(ref _totalBytes, -existing.Data.Length);
            }

            return false;
        }

        attachment = existing;
        return true;
    }

    /// <inheritdoc />
    public int PurgeExpired()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        int removedCount = 0;

        foreach (KeyValuePair<string, StoredAttachment> kvp in _entries)
        {
            if (kvp.Value.ExpiresAtUtc <= now && _entries.TryRemove(kvp))
            {
                Interlocked.Add(ref _totalBytes, -kvp.Value.Data.Length);
                removedCount++;
            }
        }

        return removedCount;
    }

    private bool TryReserveCapacity(long bytesToAdd)
    {
        while (true)
        {
            long current = Volatile.Read(ref _totalBytes);
            long updated = current + bytesToAdd;
            if (updated > _options.MaxTotalPoolBytes)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _totalBytes, updated, current) == current)
            {
                return true;
            }
        }
    }
}