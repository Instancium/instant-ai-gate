namespace InstantAIGate.Client.Tests.Attachments;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Attachments;
using InstantAIGate.Client.Configuration;
using InstantAIGate.Core.Dtos.Attachments;
using InstantAIGate.Core.Dtos.Inference;
using Microsoft.Extensions.Options;
using Xunit;

public sealed class GatewayAttachmentClientTests
{
    [Fact]
    public async Task UploadAsync_RawBytes_SendsBearerAuthAndReturnsServerMetadata()
    {
        byte[] payload = [1, 2, 3, 4, 5, 6];
        DateTimeOffset expectedExpiry = new(2026, 12, 12, 15, 0, 0, TimeSpan.Zero);

        var handler = new RecordingHttpHandler(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("http://127.0.0.1:5000/api/attachments", request.RequestUri?.ToString());
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("secret-key", request.Headers.Authorization?.Parameter);
            Assert.Equal("image/png", request.Content?.Headers.ContentType?.MediaType);

            byte[] sent = await request.Content!.ReadAsByteArrayAsync(ct);
            Assert.Equal(payload, sent);

            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = JsonContent.Create(new AttachmentUploadResponse(
                    "att-001",
                    sent.Length,
                    "image/png",
                    expectedExpiry))
            };
        });

        using var httpClient = new HttpClient(handler);
        using var client = new GatewayAttachmentClient(
            Options.Create(new GatewayOptions
            {
                BaseUrl = "http://127.0.0.1:5000",
                ApiKey = "secret-key"
            }),
            httpClient);

        AttachmentUploadResponse result = await client.UploadAsync(
            payload,
            "image/png",
            TestContext.Current.CancellationToken);

        Assert.Equal("att-001", result.AttachmentId);
        Assert.Equal(payload.Length, result.ByteLength);
        Assert.Equal("image/png", result.MediaType);
        Assert.Equal(expectedExpiry, result.ExpiresAtUtc);
    }

    [Fact]
    public async Task UploadAsync_Stream_StreamsPayloadAndReturnsAttachmentRef()
    {
        byte[] payload = new byte[1024];
        new Random(11).NextBytes(payload);

        var handler = new RecordingHttpHandler(async (request, ct) =>
        {
            byte[] sent = await request.Content!.ReadAsByteArrayAsync(ct);
            Assert.Equal(payload, sent);
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = JsonContent.Create(new AttachmentUploadResponse(
                    "att-stream-1",
                    sent.Length,
                    "image/jpeg",
                    DateTimeOffset.UtcNow.AddMinutes(3)))
            };
        });

        using var httpClient = new HttpClient(handler);
        using var client = new GatewayAttachmentClient(
            Options.Create(new GatewayOptions
            {
                BaseUrl = "http://127.0.0.1:5000",
                ApiKey = "secret-key"
            }),
            httpClient);

        using var stream = new MemoryStream(payload);
        AttachmentRefContent part = await client.PrepareAttachmentPartAsync(
            stream,
            "image/jpeg",
            TestContext.Current.CancellationToken);

        Assert.Equal("att-stream-1", part.AttachmentId);
        Assert.Equal("image/jpeg", part.MediaType);
    }

    [Fact]
    public async Task PrepareAttachmentPartAsync_RespectsInlineThresholdAndSwitchesToClaimCheckAboveThreshold()
    {
        int httpCalls = 0;
        var handler = new RecordingHttpHandler((request, _) =>
        {
            httpCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = JsonContent.Create(new AttachmentUploadResponse(
                    $"att-{httpCalls}",
                    128,
                    "image/jpeg",
                    DateTimeOffset.UtcNow.AddMinutes(3)))
            });
        });

        using var httpClient = new HttpClient(handler);
        using var client = new GatewayAttachmentClient(
            Options.Create(new GatewayOptions
            {
                BaseUrl = "http://127.0.0.1:5000",
                ApiKey = "secret-key",
                InlineAttachmentThresholdBytes = 64
            }),
            httpClient);

        // Below threshold -> inline Base64 without HTTP call.
        byte[] smallBytes = [1, 2, 3, 4];
        MessageContent smallPart = await client.PrepareAttachmentPartAsync(
            smallBytes,
            "image/png",
            TestContext.Current.CancellationToken);

        ImageBase64Content inline = Assert.IsType<ImageBase64Content>(smallPart);
        Assert.Equal(Convert.ToBase64String(smallBytes), inline.Base64);
        Assert.Equal(0, httpCalls);

        // Above threshold -> HTTP Claim-Check upload returning AttachmentRefContent.
        byte[] largeBytes = new byte[128];
        MessageContent largePart = await client.PrepareAttachmentPartAsync(
            largeBytes,
            "image/jpeg",
            TestContext.Current.CancellationToken);

        AttachmentRefContent claimRef = Assert.IsType<AttachmentRefContent>(largePart);
        Assert.Equal("att-1", claimRef.AttachmentId);
        Assert.Equal("image/jpeg", claimRef.MediaType);
        Assert.Equal(1, httpCalls);
    }

    [Fact]
    public async Task PrepareMessageAsync_WhenThresholdZero_UploadsAllAttachmentsAndPreservesText()
    {
        int uploadCount = 0;
        var handler = new RecordingHttpHandler((_, _) =>
        {
            int id = ++uploadCount;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = JsonContent.Create(new AttachmentUploadResponse(
                    $"att-zero-{id}",
                    3,
                    "image/png",
                    DateTimeOffset.UtcNow.AddMinutes(3)))
            });
        });

        using var httpClient = new HttpClient(handler);
        using var client = new GatewayAttachmentClient(
            Options.Create(new GatewayOptions
            {
                BaseUrl = "http://127.0.0.1:5000",
                ApiKey = "secret-key",
                InlineAttachmentThresholdBytes = 0
            }),
            httpClient);

        ChatMessage message = await client.PrepareMessageAsync(
            "user",
            "Compare these two images",
            [
                new BinaryAttachment(new byte[] { 1, 2, 3 }, "image/png"),
                new BinaryAttachment(new byte[] { 4, 5, 6 }, "image/png")
            ],
            TestContext.Current.CancellationToken);

        Assert.Equal("user", message.Role);
        Assert.Equal(3, message.Parts.Count);
        Assert.Equal("Compare these two images", Assert.IsType<TextContent>(message.Parts[0]).Text);
        Assert.Equal("att-zero-1", Assert.IsType<AttachmentRefContent>(message.Parts[1]).AttachmentId);
        Assert.Equal("att-zero-2", Assert.IsType<AttachmentRefContent>(message.Parts[2]).AttachmentId);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(HttpStatusCode.InsufficientStorage)]
    public async Task UploadAsync_WhenServerRejectsRequest_ThrowsHttpRequestExceptionWithStatusCode(HttpStatusCode statusCode)
    {
        var handler = new RecordingHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(statusCode)
        {
            Content = new StringContent("{\"error\":\"rejected\"}")
        }));

        using var httpClient = new HttpClient(handler);
        using var client = new GatewayAttachmentClient(
            Options.Create(new GatewayOptions
            {
                BaseUrl = "http://127.0.0.1:5000",
                ApiKey = "secret-key"
            }),
            httpClient);

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.UploadAsync(new byte[] { 1, 2, 3 }, "image/png", TestContext.Current.CancellationToken));

        Assert.Equal(statusCode, ex.StatusCode);
    }

    private sealed class RecordingHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}