namespace InstantAIGate.Core.Services.Inference;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Interfaces.Inference;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;

/// <summary>
/// Thread-safe, strictly RAM-bounded <see cref="IKvCacheSnapshotStore"/> enforcing hard per-snapshot
/// and aggregate byte ceilings with O(1) LRU eviction and deterministic TTL expiration.
/// WHY SINGLE LOCK OVER DICTIONARY + LINKED LIST: keeps byte accounting, count limits, and LRU order
/// strictly atomic without drift or unbounded memory growth under concurrent session churn.
/// </summary>
public sealed class InMemoryKvCacheSnapshotStore : IKvCacheSnapshotStore
{
    private readonly KvCacheOffloadSettings _options;
    private readonly TimeProvider _timeProvider;
    private readonly object _syncLock = new();
    private readonly Dictionary<string, LinkedListNode<KvCacheSnapshot>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<KvCacheSnapshot> _lruOrder = new();
    private long _currentTotalBytes;

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryKvCacheSnapshotStore"/> class.
    /// </summary>
    public InMemoryKvCacheSnapshotStore(
        IOptions<KvCacheOffloadSettings> options,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public bool IsEnabled => _options.Enabled;

    /// <inheritdoc />
    public long MaxSnapshotBytes => _options.Enabled ? _options.MaxSnapshotBytes : 0L;

    /// <inheritdoc />
    public long CurrentTotalBytes
    {
        get
        {
            lock (_syncLock)
            {
                return _currentTotalBytes;
            }
        }
    }

    /// <inheritdoc />
    public int CurrentItemCount
    {
        get
        {
            lock (_syncLock)
            {
                return _entries.Count;
            }
        }
    }

    /// <inheritdoc />
    public KvCacheSnapshotStoreResult TryStore(
        string sessionId,
        KvCacheSnapshotFingerprint fingerprint,
        byte[] stateBytes,
        int pastTokens,
        int[] tokenSequence)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(fingerprint);
        ArgumentNullException.ThrowIfNull(tokenSequence);

        if (!_options.Enabled)
        {
            return KvCacheSnapshotStoreResult.Fail(KvCacheSnapshotStoreFailure.Disabled);
        }

        if (stateBytes is null || stateBytes.Length == 0 || pastTokens <= 0)
        {
            return KvCacheSnapshotStoreResult.Fail(KvCacheSnapshotStoreFailure.EmptyPayload);
        }

        long payloadBytes = stateBytes.LongLength;
        if (payloadBytes > _options.MaxSnapshotBytes)
        {
            return KvCacheSnapshotStoreResult.Fail(KvCacheSnapshotStoreFailure.SnapshotTooLarge);
        }

        if (payloadBytes > _options.MaxTotalPoolBytes)
        {
            return KvCacheSnapshotStoreResult.Fail(KvCacheSnapshotStoreFailure.PoolCapacityExceeded);
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset expiresAt = now + _options.SnapshotTtl;
        int[] tokenCopy = tokenSequence.Length > 0 ? (int[])tokenSequence.Clone() : Array.Empty<int>();
        var snapshot = new KvCacheSnapshot(
            sessionId,
            fingerprint,
            stateBytes,
            pastTokens,
            tokenCopy,
            now,
            expiresAt);

        lock (_syncLock)
        {
            PurgeExpiredLocked(now);

            if (_entries.TryGetValue(sessionId, out LinkedListNode<KvCacheSnapshot>? existingNode))
            {
                RemoveNodeLocked(existingNode);
            }

            int evictedCount = 0;
            while ((_currentTotalBytes + payloadBytes > _options.MaxTotalPoolBytes
                    || _entries.Count >= _options.MaxSnapshots)
                && _lruOrder.Last is LinkedListNode<KvCacheSnapshot> oldestNode)
            {
                RemoveNodeLocked(oldestNode);
                evictedCount++;
            }

            if (_currentTotalBytes + payloadBytes > _options.MaxTotalPoolBytes
                || _entries.Count >= _options.MaxSnapshots)
            {
                return KvCacheSnapshotStoreResult.Fail(KvCacheSnapshotStoreFailure.PoolCapacityExceeded);
            }

            LinkedListNode<KvCacheSnapshot> newNode = _lruOrder.AddFirst(snapshot);
            _entries[sessionId] = newNode;
            _currentTotalBytes += payloadBytes;
            return KvCacheSnapshotStoreResult.Ok(evictedCount);
        }
    }

    /// <inheritdoc />
    public bool TryTake(
        string sessionId,
        KvCacheSnapshotFingerprint expectedFingerprint,
        out KvCacheSnapshot? snapshot)
    {
        snapshot = null;
        if (string.IsNullOrWhiteSpace(sessionId) || expectedFingerprint is null)
        {
            return false;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_syncLock)
        {
            if (!_entries.TryGetValue(sessionId, out LinkedListNode<KvCacheSnapshot>? node))
            {
                return false;
            }

            RemoveNodeLocked(node);
            KvCacheSnapshot candidate = node.Value;

            if (now >= candidate.ExpiresAtUtc || !candidate.Fingerprint.Matches(expectedFingerprint))
            {
                return false;
            }

            snapshot = candidate;
            return true;
        }
    }

    /// <inheritdoc />
    public bool TryPeekMetadata(
        string sessionId,
        KvCacheSnapshotFingerprint expectedFingerprint,
        out int pastTokens,
        out int[] tokenSequence)
    {
        pastTokens = 0;
        tokenSequence = Array.Empty<int>();
        if (string.IsNullOrWhiteSpace(sessionId) || expectedFingerprint is null)
        {
            return false;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_syncLock)
        {
            if (!_entries.TryGetValue(sessionId, out LinkedListNode<KvCacheSnapshot>? node))
            {
                return false;
            }

            KvCacheSnapshot candidate = node.Value;
            if (now >= candidate.ExpiresAtUtc || !candidate.Fingerprint.Matches(expectedFingerprint))
            {
                RemoveNodeLocked(node);
                return false;
            }

            // Touch LRU position on reconnect so actively reattaching clients stay warm.
            _lruOrder.Remove(node);
            _lruOrder.AddFirst(node);

            pastTokens = candidate.PastTokens;
            tokenSequence = candidate.TokenSequence.Length > 0
                ? (int[])candidate.TokenSequence.Clone()
                : Array.Empty<int>();
            return true;
        }
    }

    /// <inheritdoc />
    public bool Contains(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_syncLock)
        {
            if (!_entries.TryGetValue(sessionId, out LinkedListNode<KvCacheSnapshot>? node))
            {
                return false;
            }

            if (now >= node.Value.ExpiresAtUtc)
            {
                RemoveNodeLocked(node);
                return false;
            }

            return true;
        }
    }

    /// <inheritdoc />
    public bool TryRemove(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        lock (_syncLock)
        {
            if (!_entries.TryGetValue(sessionId, out LinkedListNode<KvCacheSnapshot>? node))
            {
                return false;
            }

            RemoveNodeLocked(node);
            return true;
        }
    }

    /// <inheritdoc />
    public int RemoveByRepoId(string repoId)
    {
        if (string.IsNullOrWhiteSpace(repoId))
        {
            return 0;
        }

        lock (_syncLock)
        {
            int removed = 0;
            LinkedListNode<KvCacheSnapshot>? current = _lruOrder.First;
            while (current is not null)
            {
                LinkedListNode<KvCacheSnapshot>? next = current.Next;
                if (string.Equals(current.Value.Fingerprint.RepoId, repoId, StringComparison.OrdinalIgnoreCase))
                {
                    RemoveNodeLocked(current);
                    removed++;
                }
                current = next;
            }

            return removed;
        }
    }

    /// <inheritdoc />
    public int PurgeExpired()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_syncLock)
        {
            return PurgeExpiredLocked(now);
        }
    }

    /// <inheritdoc />
    public void Clear()
    {
        lock (_syncLock)
        {
            _entries.Clear();
            _lruOrder.Clear();
            _currentTotalBytes = 0L;
        }
    }

    private int PurgeExpiredLocked(DateTimeOffset now)
    {
        int purged = 0;
        LinkedListNode<KvCacheSnapshot>? current = _lruOrder.Last;
        while (current is not null)
        {
            LinkedListNode<KvCacheSnapshot>? previous = current.Previous;
            if (now >= current.Value.ExpiresAtUtc)
            {
                RemoveNodeLocked(current);
                purged++;
            }
            current = previous;
        }

        return purged;
    }

    private void RemoveNodeLocked(LinkedListNode<KvCacheSnapshot> node)
    {
        _entries.Remove(node.Value.SessionId);
        _lruOrder.Remove(node);
        _currentTotalBytes = Math.Max(0L, _currentTotalBytes - node.Value.ByteLength);
    }
}