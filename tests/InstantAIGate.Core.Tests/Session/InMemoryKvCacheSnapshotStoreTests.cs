namespace InstantAIGate.Core.Tests.Session;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Interfaces.Inference;
using InstantAIGate.Core.Services.Inference;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

public sealed class InMemoryKvCacheSnapshotStoreTests
{
    private static KvCacheSnapshotFingerprint DefaultFingerprint(string repoId = "qwen3-vl-8b-instruct") =>
        new(repoId, ContextSize: 8192, KvCacheQuantization: "Q8_0", FlashAttention: true);

    private static InMemoryKvCacheSnapshotStore CreateStore(
        FakeTimeProvider timeProvider,
        bool enabled = true,
        long maxTotalPoolBytes = 1024,
        long maxSnapshotBytes = 512,
        int maxSnapshots = 4,
        int ttlMinutes = 30)
    {
        var settings = new KvCacheOffloadSettings
        {
            Enabled = enabled,
            MaxTotalPoolBytes = maxTotalPoolBytes,
            MaxSnapshotBytes = maxSnapshotBytes,
            MaxSnapshots = maxSnapshots,
            SnapshotTtlMinutes = ttlMinutes
        };
        return new InMemoryKvCacheSnapshotStore(Options.Create(settings), timeProvider);
    }

    [Fact]
    public void Validate_WhenDisabled_AllowsNonPositiveBounds()
    {
        var settings = new KvCacheOffloadSettings
        {
            Enabled = false,
            MaxTotalPoolBytes = 0,
            MaxSnapshotBytes = 0,
            MaxSnapshots = 0,
            SnapshotTtlMinutes = 0
        };

        var exception = Record.Exception(() => settings.Validate());
        Assert.Null(exception);
    }

    [Theory]
    [InlineData(0, 100, 4, 10)]
    [InlineData(100, 0, 4, 10)]
    [InlineData(100, 200, 4, 10)]
    [InlineData(100, 100, 0, 10)]
    [InlineData(100, 100, 4, 0)]
    public void Validate_WhenEnabledWithInvalidBounds_ThrowsArgumentOutOfRangeException(
        long maxTotal,
        long maxSnapshot,
        int maxSnapshots,
        int ttlMinutes)
    {
        var settings = new KvCacheOffloadSettings
        {
            Enabled = true,
            MaxTotalPoolBytes = maxTotal,
            MaxSnapshotBytes = maxSnapshot,
            MaxSnapshots = maxSnapshots,
            SnapshotTtlMinutes = ttlMinutes
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => settings.Validate());
    }

    [Fact]
    public void TryStore_WhenDisabledOrEmpty_RejectsWithoutMutatingPool()
    {
        var time = new FakeTimeProvider();
        var disabledStore = CreateStore(time, enabled: false);

        var disabledResult = disabledStore.TryStore("s1", DefaultFingerprint(), new byte[16], 10, [1, 2]);
        Assert.False(disabledResult.Succeeded);
        Assert.Equal(KvCacheSnapshotStoreFailure.Disabled, disabledResult.Failure);
        Assert.Equal(0, disabledStore.CurrentItemCount);

        var enabledStore = CreateStore(time, enabled: true);
        var emptyBytesResult = enabledStore.TryStore("s1", DefaultFingerprint(), Array.Empty<byte>(), 10, [1, 2]);
        Assert.False(emptyBytesResult.Succeeded);
        Assert.Equal(KvCacheSnapshotStoreFailure.EmptyPayload, emptyBytesResult.Failure);

        var zeroTokensResult = enabledStore.TryStore("s1", DefaultFingerprint(), new byte[16], 0, Array.Empty<int>());
        Assert.False(zeroTokensResult.Succeeded);
        Assert.Equal(KvCacheSnapshotStoreFailure.EmptyPayload, zeroTokensResult.Failure);
        Assert.Equal(0L, enabledStore.CurrentTotalBytes);
    }

    [Fact]
    public void TryStore_WhenSnapshotExceedsMaxSnapshotBytes_RejectsWithoutEvictingExistingEntries()
    {
        var time = new FakeTimeProvider();
        var store = CreateStore(time, maxTotalPoolBytes: 1000, maxSnapshotBytes: 400, maxSnapshots: 4);
        var fp = DefaultFingerprint();

        Assert.True(store.TryStore("s1", fp, new byte[300], 50, [1, 2, 3]).Succeeded);
        Assert.True(store.TryStore("s2", fp, new byte[300], 60, [4, 5, 6]).Succeeded);

        var oversizedResult = store.TryStore("s3", fp, new byte[401], 90, [7, 8]);

        Assert.False(oversizedResult.Succeeded);
        Assert.Equal(KvCacheSnapshotStoreFailure.SnapshotTooLarge, oversizedResult.Failure);
        Assert.Equal(0, oversizedResult.EvictedCount);
        Assert.Equal(2, store.CurrentItemCount);
        Assert.Equal(600L, store.CurrentTotalBytes);
        Assert.True(store.Contains("s1"));
        Assert.True(store.Contains("s2"));
    }

    [Fact]
    public void TryStore_EnforcesByteCeiling_WithDeterministicLruEviction()
    {
        var time = new FakeTimeProvider();
        var store = CreateStore(time, maxTotalPoolBytes: 600, maxSnapshotBytes: 500, maxSnapshots: 10);
        var fp = DefaultFingerprint();

        Assert.True(store.TryStore("s1", fp, new byte[250], 10, [1]).Succeeded);
        Assert.True(store.TryStore("s2", fp, new byte[250], 20, [2]).Succeeded);

        // Storing 300 bytes requires freeing at least 200 bytes -> s1 (oldest) is evicted.
        var third = store.TryStore("s3", fp, new byte[300], 30, [3]);

        Assert.True(third.Succeeded);
        Assert.Equal(1, third.EvictedCount);
        Assert.False(store.Contains("s1"));
        Assert.True(store.Contains("s2"));
        Assert.True(store.Contains("s3"));
        Assert.Equal(550L, store.CurrentTotalBytes);
        Assert.Equal(2, store.CurrentItemCount);
    }

    [Fact]
    public void TryStore_EnforcesMaxSnapshotsCountCeiling_WithLruEviction()
    {
        var time = new FakeTimeProvider();
        var store = CreateStore(time, maxTotalPoolBytes: 10_000, maxSnapshotBytes: 1_000, maxSnapshots: 2);
        var fp = DefaultFingerprint();

        Assert.True(store.TryStore("s1", fp, new byte[100], 10, [1]).Succeeded);
        Assert.True(store.TryStore("s2", fp, new byte[100], 20, [2]).Succeeded);

        var third = store.TryStore("s3", fp, new byte[100], 30, [3]);

        Assert.True(third.Succeeded);
        Assert.Equal(1, third.EvictedCount);
        Assert.False(store.Contains("s1"));
        Assert.True(store.Contains("s2"));
        Assert.True(store.Contains("s3"));
        Assert.Equal(2, store.CurrentItemCount);
        Assert.Equal(200L, store.CurrentTotalBytes);
    }

    [Fact]
    public void TryPeekMetadata_PromotesEntryToMru_PreventingEvictionOfReattachingSession()
    {
        var time = new FakeTimeProvider();
        var store = CreateStore(time, maxTotalPoolBytes: 10_000, maxSnapshotBytes: 1_000, maxSnapshots: 2);
        var fp = DefaultFingerprint();

        Assert.True(store.TryStore("s1", fp, new byte[100], 11, [101, 102]).Succeeded);
        Assert.True(store.TryStore("s2", fp, new byte[100], 22, [201, 202]).Succeeded);

        // Touch s1 via metadata peek (simulating client JoinSession after reconnect).
        Assert.True(store.TryPeekMetadata("s1", fp, out int pastTokens, out int[] tokens));
        Assert.Equal(11, pastTokens);
        Assert.Equal(new[] { 101, 102 }, tokens);

        // Adding s3 must now evict s2 (LRU), keeping s1 warm.
        var third = store.TryStore("s3", fp, new byte[100], 33, [301]);
        Assert.True(third.Succeeded);
        Assert.True(store.Contains("s1"));
        Assert.False(store.Contains("s2"));
        Assert.True(store.Contains("s3"));
    }

    [Fact]
    public void TryStore_ReplacingExistingSession_ReclaimsPreviousByteAccounting()
    {
        var time = new FakeTimeProvider();
        var store = CreateStore(time, maxTotalPoolBytes: 1000, maxSnapshotBytes: 1000, maxSnapshots: 4);
        var fp = DefaultFingerprint();

        Assert.True(store.TryStore("s1", fp, new byte[400], 40, [1, 2]).Succeeded);
        Assert.Equal(400L, store.CurrentTotalBytes);

        Assert.True(store.TryStore("s1", fp, new byte[150], 15, [1]).Succeeded);
        Assert.Equal(1, store.CurrentItemCount);
        Assert.Equal(150L, store.CurrentTotalBytes);

        Assert.True(store.TryTake("s1", fp, out KvCacheSnapshot? taken));
        Assert.NotNull(taken);
        Assert.Equal(15, taken.PastTokens);
        Assert.Equal(150, taken.StateBytes.Length);
        Assert.Equal(0L, store.CurrentTotalBytes);
        Assert.Equal(0, store.CurrentItemCount);
    }

    [Fact]
    public void TryTake_WhenExpired_ReturnsFalseAndReclaimsBytesImmediately()
    {
        var time = new FakeTimeProvider();
        var store = CreateStore(time, ttlMinutes: 15);
        var fp = DefaultFingerprint();

        Assert.True(store.TryStore("s1", fp, new byte[256], 42, [1, 2, 3]).Succeeded);
        Assert.Equal(256L, store.CurrentTotalBytes);

        time.Advance(TimeSpan.FromMinutes(16));

        Assert.False(store.TryTake("s1", fp, out KvCacheSnapshot? snapshot));
        Assert.Null(snapshot);
        Assert.Equal(0L, store.CurrentTotalBytes);
        Assert.Equal(0, store.CurrentItemCount);
    }

    [Theory]
    [InlineData("other-model", 8192, "Q8_0", true)]
    [InlineData("qwen3-vl-8b-instruct", 4096, "Q8_0", true)]
    [InlineData("qwen3-vl-8b-instruct", 8192, "F16", true)]
    [InlineData("qwen3-vl-8b-instruct", 8192, "Q8_0", false)]
    public void TryTake_WhenFingerprintMismatches_DiscardsSnapshotAndReclaimsRam(
        string otherRepoId,
        int otherContextSize,
        string otherQuant,
        bool otherFlashAttention)
    {
        var time = new FakeTimeProvider();
        var store = CreateStore(time);
        var originalFp = DefaultFingerprint();
        var mismatchedFp = new KvCacheSnapshotFingerprint(otherRepoId, otherContextSize, otherQuant, otherFlashAttention);

        Assert.True(store.TryStore("s1", originalFp, new byte[200], 50, [10, 20]).Succeeded);

        Assert.False(store.TryTake("s1", mismatchedFp, out KvCacheSnapshot? snapshot));
        Assert.Null(snapshot);
        Assert.Equal(0L, store.CurrentTotalBytes);
        Assert.Equal(0, store.CurrentItemCount);
    }

    [Fact]
    public void RemoveByRepoId_EvictsOnlyMatchingModelSnapshots_CaseInsensitively()
    {
        var time = new FakeTimeProvider();
        var store = CreateStore(time, maxTotalPoolBytes: 2048, maxSnapshotBytes: 512, maxSnapshots: 8);

        Assert.True(store.TryStore("s1", DefaultFingerprint("qwen3-vl-8b-instruct"), new byte[100], 10, [1]).Succeeded);
        Assert.True(store.TryStore("s2", DefaultFingerprint("QWEN3-VL-8B-INSTRUCT"), new byte[150], 20, [2]).Succeeded);
        Assert.True(store.TryStore("s3", DefaultFingerprint("qwen3-4b-instruct"), new byte[200], 30, [3]).Succeeded);

        int removed = store.RemoveByRepoId("qwen3-vl-8b-instruct");

        Assert.Equal(2, removed);
        Assert.False(store.Contains("s1"));
        Assert.False(store.Contains("s2"));
        Assert.True(store.Contains("s3"));
        Assert.Equal(200L, store.CurrentTotalBytes);
        Assert.Equal(1, store.CurrentItemCount);
    }

    [Fact]
    public void PurgeExpired_RemovesOnlyStaleSnapshotsAndPreservesFreshOnes()
    {
        var time = new FakeTimeProvider();
        var store = CreateStore(time, maxTotalPoolBytes: 2048, maxSnapshotBytes: 512, maxSnapshots: 8, ttlMinutes: 10);
        var fp = DefaultFingerprint();

        Assert.True(store.TryStore("old-session", fp, new byte[120], 10, [1]).Succeeded);
        time.Advance(TimeSpan.FromMinutes(6));
        Assert.True(store.TryStore("fresh-session", fp, new byte[180], 20, [2]).Succeeded);

        time.Advance(TimeSpan.FromMinutes(5)); // old: 11m (expired), fresh: 5m (live)

        int purged = store.PurgeExpired();

        Assert.Equal(1, purged);
        Assert.False(store.Contains("old-session"));
        Assert.True(store.Contains("fresh-session"));
        Assert.Equal(180L, store.CurrentTotalBytes);
        Assert.Equal(1, store.CurrentItemCount);
    }

    [Fact]
    public async Task ConcurrentStorePeekTakeAndPurge_MaintainsBoundedConsistentAccounting()
    {
        var time = new FakeTimeProvider();
        const long maxPoolBytes = 2048;
        const int maxSnapshots = 8;
        var store = CreateStore(
            time,
            maxTotalPoolBytes: maxPoolBytes,
            maxSnapshotBytes: 256,
            maxSnapshots: maxSnapshots,
            ttlMinutes: 30);
        var fp = DefaultFingerprint();

        var tasks = new List<Task>();
        for (int worker = 0; worker < 8; worker++)
        {
            int workerId = worker;
            tasks.Add(Task.Run(() =>
            {
                for (int i = 0; i < 100; i++)
                {
                    string sessionId = $"session-{(workerId * 13 + i) % 16}";
                    store.TryStore(sessionId, fp, new byte[128 + (i % 64)], i + 1, [i, workerId]);
                    store.TryPeekMetadata(sessionId, fp, out _, out _);
                    if (i % 3 == 0)
                    {
                        store.TryTake(sessionId, fp, out _);
                    }
                    if (i % 7 == 0)
                    {
                        store.PurgeExpired();
                    }

                    Assert.InRange(store.CurrentTotalBytes, 0L, maxPoolBytes);
                    Assert.InRange(store.CurrentItemCount, 0, maxSnapshots);
                }
            }));
        }

        await Task.WhenAll(tasks);

        store.Clear();
        Assert.Equal(0L, store.CurrentTotalBytes);
        Assert.Equal(0, store.CurrentItemCount);
    }
}