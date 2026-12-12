namespace InstantAIGate.Core.Tests.Server;

using System;
using System.Collections.Generic;
using System.Text.Json;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Exceptions;
using InstantAIGate.Server.Configuration;
using InstantAIGate.Server.Services.Attachments;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class InMemoryAttachmentStoreTests
{
    private static InMemoryAttachmentStore CreateStore(
        FakeTimeProvider timeProvider,
        long maxAttachmentBytes = 4096,
        long maxTotalPoolBytes = 8192,
        int defaultTtlSeconds = 60,
        bool consumeOnRead = true)
    {
        var options = Options.Create(new AttachmentStorageOptions
        {
            MaxAttachmentBytes = maxAttachmentBytes,
            MaxTotalPoolBytes = maxTotalPoolBytes,
            DefaultTtlSeconds = defaultTtlSeconds,
            CleanupIntervalSeconds = 10,
            ConsumeOnRead = consumeOnRead
        });

        return new InMemoryAttachmentStore(options, timeProvider);
    }

    [Fact]
    public void TryStore_AndTryConsume_RoundTripsBytesAndReclaimsMemoryImmediately()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
        var store = CreateStore(clock);
        byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];

        AttachmentStoreResult stored = store.TryStore(payload, "image/png");

        Assert.True(stored.Succeeded);
        Assert.NotNull(stored.Attachment);
        Assert.Equal(32, stored.Attachment!.AttachmentId.Length);
        Assert.Equal("image/png", stored.Attachment.MediaType);
        Assert.Equal(clock.GetUtcNow().AddSeconds(60), stored.Attachment.ExpiresAtUtc);
        Assert.Equal(payload.Length, store.CurrentTotalBytes);
        Assert.Equal(1, store.CurrentItemCount);

        bool consumed = store.TryConsume(stored.Attachment.AttachmentId, out StoredAttachment? retrieved);

        Assert.True(consumed);
        Assert.NotNull(retrieved);
        Assert.Equal(payload, retrieved!.Data);
        Assert.Equal(0, store.CurrentTotalBytes);
        Assert.Equal(0, store.CurrentItemCount);

        // Second consume fails because ConsumeOnRead is true.
        Assert.False(store.TryConsume(stored.Attachment.AttachmentId, out _));
    }

    [Fact]
    public void TryConsume_WhenConsumeOnReadDisabled_AllowsRepeatedReadsUntilExpiry()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
        var store = CreateStore(clock, defaultTtlSeconds: 30, consumeOnRead: false);
        byte[] payload = [10, 20, 30];

        AttachmentStoreResult stored = store.TryStore(payload, "image/jpeg");
        Assert.True(stored.Succeeded);

        Assert.True(store.TryConsume(stored.Attachment!.AttachmentId, out StoredAttachment? first));
        Assert.True(store.TryConsume(stored.Attachment.AttachmentId, out StoredAttachment? second));
        Assert.Equal(payload, first!.Data);
        Assert.Equal(payload, second!.Data);
        Assert.Equal(payload.Length, store.CurrentTotalBytes);

        clock.Advance(TimeSpan.FromSeconds(31));

        Assert.False(store.TryConsume(stored.Attachment.AttachmentId, out _));
        Assert.Equal(0, store.CurrentTotalBytes);
        Assert.Equal(0, store.CurrentItemCount);
    }

    [Fact]
    public void TryStore_RejectsEmptyAndOversizedPayloadsWithoutMutatingPoolAccounting()
    {
        var clock = new FakeTimeProvider();
        var store = CreateStore(clock, maxAttachmentBytes: 1024, maxTotalPoolBytes: 4096);

        AttachmentStoreResult empty = store.TryStore([], "image/png");
        Assert.False(empty.Succeeded);
        Assert.Equal(AttachmentStoreFailure.EmptyPayload, empty.Failure);

        AttachmentStoreResult oversized = store.TryStore(new byte[1025], "image/png");
        Assert.False(oversized.Succeeded);
        Assert.Equal(AttachmentStoreFailure.AttachmentTooLarge, oversized.Failure);

        Assert.Equal(0, store.CurrentTotalBytes);
        Assert.Equal(0, store.CurrentItemCount);
    }

    [Fact]
    public void TryStore_EnforcesPoolCeilingAndPurgesExpiredItemsBeforeRejecting()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
        var store = CreateStore(clock, maxAttachmentBytes: 2048, maxTotalPoolBytes: 4096, defaultTtlSeconds: 30);

        AttachmentStoreResult first = store.TryStore(new byte[2048], "image/jpeg");
        AttachmentStoreResult second = store.TryStore(new byte[2048], "image/jpeg");
        Assert.True(first.Succeeded);
        Assert.True(second.Succeeded);
        Assert.Equal(4096, store.CurrentTotalBytes);

        // Pool is full while both items are live.
        AttachmentStoreResult rejected = store.TryStore(new byte[1024], "image/jpeg");
        Assert.False(rejected.Succeeded);
        Assert.Equal(AttachmentStoreFailure.PoolCapacityExceeded, rejected.Failure);

        // Once TTL elapses, TryStore purges expired entries automatically and accepts the new payload.
        clock.Advance(TimeSpan.FromSeconds(31));
        AttachmentStoreResult acceptedAfterExpiry = store.TryStore(new byte[1024], "image/jpeg");

        Assert.True(acceptedAfterExpiry.Succeeded);
        Assert.Equal(1024, store.CurrentTotalBytes);
        Assert.Equal(1, store.CurrentItemCount);
    }

    [Fact]
    public void PurgeExpired_EvictsOnlyExpiredEntriesAndReclaimsExactByteCount()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
        var store = CreateStore(clock, maxAttachmentBytes: 4096, maxTotalPoolBytes: 8192, defaultTtlSeconds: 60);

        AttachmentStoreResult shortLived = store.TryStore(new byte[500], "image/png", ttlOverride: TimeSpan.FromSeconds(10));
        AttachmentStoreResult longLived = store.TryStore(new byte[700], "image/png", ttlOverride: TimeSpan.FromSeconds(120));
        Assert.True(shortLived.Succeeded);
        Assert.True(longLived.Succeeded);
        Assert.Equal(1200, store.CurrentTotalBytes);

        clock.Advance(TimeSpan.FromSeconds(15));
        int purged = store.PurgeExpired();

        Assert.Equal(1, purged);
        Assert.Equal(700, store.CurrentTotalBytes);
        Assert.Equal(1, store.CurrentItemCount);
        Assert.False(store.TryConsume(shortLived.Attachment!.AttachmentId, out _));
        Assert.True(store.TryConsume(longLived.Attachment!.AttachmentId, out _));
        Assert.Equal(0, store.CurrentTotalBytes);
    }

    [Fact]
    public void AttachmentRefContent_RoundTripsPolymorphicallyThroughSystemTextJson()
    {
        var message = new ChatMessage(
            "user",
            [
                new TextContent("Inspect this diagram"),
                new AttachmentRefContent("abc123def456", "image/jpeg")
            ]);

        string json = JsonSerializer.Serialize(message);
        ChatMessage? restored = JsonSerializer.Deserialize<ChatMessage>(json);

        Assert.NotNull(restored);
        Assert.Equal("user", restored!.Role);
        Assert.Equal(2, restored.Parts.Count);
        TextContent text = Assert.IsType<TextContent>(restored.Parts[0]);
        AttachmentRefContent attachmentRef = Assert.IsType<AttachmentRefContent>(restored.Parts[1]);
        Assert.Equal("Inspect this diagram", text.Text);
        Assert.Equal("abc123def456", attachmentRef.AttachmentId);
        Assert.Equal("image/jpeg", attachmentRef.MediaType);
    }

    [Fact]
    public void AttachmentContentResolver_ResolvesAttachmentRefToImageBase64AndPreservesFastPath()
    {
        var clock = new FakeTimeProvider();
        var store = CreateStore(clock);
        var resolver = new AttachmentContentResolver(store);

        // Fast path: message without AttachmentRefContent returns exact same reference.
        var plainMessage = new ChatMessage("user", "Hello");
        Assert.Same(plainMessage, resolver.ResolveMessage("sess-1", plainMessage));

        byte[] rawBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A];
        AttachmentStoreResult staged = store.TryStore(rawBytes, "image/png");
        Assert.True(staged.Succeeded);

        var claimCheckMessage = new ChatMessage(
            "user",
            [
                new TextContent("Describe"),
                new AttachmentRefContent(staged.Attachment!.AttachmentId, "image/png")
            ]);

        ChatMessage resolved = resolver.ResolveMessage("sess-1", claimCheckMessage);

        Assert.NotSame(claimCheckMessage, resolved);
        Assert.Equal(2, resolved.Parts.Count);
        Assert.IsType<TextContent>(resolved.Parts[0]);
        ImageBase64Content materialized = Assert.IsType<ImageBase64Content>(resolved.Parts[1]);
        Assert.Equal(Convert.ToBase64String(rawBytes), materialized.Base64);
        Assert.Equal("image/png", materialized.MediaType);
        Assert.Equal(0, store.CurrentTotalBytes);
    }

    [Fact]
    public void AttachmentContentResolver_WhenAttachmentMissingOrExpired_ThrowsAttachmentNotFound()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
        var store = CreateStore(clock, defaultTtlSeconds: 10);
        var resolver = new AttachmentContentResolver(store);

        AttachmentStoreResult staged = store.TryStore([1, 2, 3], "image/jpeg");
        Assert.True(staged.Succeeded);
        clock.Advance(TimeSpan.FromSeconds(11));

        var message = new ChatMessage(
            "user",
            [new AttachmentRefContent(staged.Attachment!.AttachmentId, "image/jpeg")]);

        GatewayOperationException ex = Assert.Throws<GatewayOperationException>(
            () => resolver.ResolveMessage("sess-expired", message));

        Assert.Equal("sess-expired", ex.SessionId);
        Assert.Equal(GatewayErrorCode.AttachmentNotFound, ex.ErrorCode);
    }
}