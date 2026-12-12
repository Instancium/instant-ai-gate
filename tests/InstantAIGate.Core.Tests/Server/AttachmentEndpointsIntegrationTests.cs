namespace InstantAIGate.Core.Tests.Server;

using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using InstantAIGate.Core.Dtos.Attachments;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Exceptions;
using InstantAIGate.Server.Configuration;
using InstantAIGate.Server.Endpoints;
using InstantAIGate.Server.Services.Attachments;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

[Collection(GatewayServerCollection.Name)]
public sealed class AttachmentEndpointsIntegrationTests
{
    private readonly GatewayTestFixture _fixture;
    private readonly HttpClient _client;

    public AttachmentEndpointsIntegrationTests(GatewayTestFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.CreatePublicClient();
    }

    [Fact]
    public async Task PostAttachments_WithoutApiKey_Returns401Unauthorized()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, AttachmentEndpoints.UploadRoute)
        {
            Content = new ByteArrayContent([1, 2, 3, 4])
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");

        using HttpResponseMessage response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task PostAttachments_RawBinaryStream_Returns201AndStagesInRamOnly()
    {
        byte[] payload = new byte[4096];
        new Random(42).NextBytes(payload);

        using var request = new HttpRequestMessage(HttpMethod.Post, AttachmentEndpoints.UploadRoute)
        {
            Content = new ByteArrayContent(payload)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _fixture.ServerOptions.AdminApiKey);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");

        using HttpResponseMessage response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());

        AttachmentUploadResponse? uploaded = await response.Content.ReadFromJsonAsync<AttachmentUploadResponse>();
        Assert.NotNull(uploaded);
        Assert.False(string.IsNullOrWhiteSpace(uploaded!.AttachmentId));
        Assert.Equal(payload.Length, uploaded.ByteLength);
        Assert.Equal("image/jpeg", uploaded.MediaType);
        Assert.True(uploaded.ExpiresAtUtc > DateTimeOffset.UtcNow);

        // Verify Claim-Check resolution materializes exact bytes and consumes the RAM slot.
        IAttachmentContentResolver resolver = _fixture.Services.GetRequiredService<IAttachmentContentResolver>();
        var message = new ChatMessage(
            "user",
            [
                new TextContent("Analyze image"),
                new AttachmentRefContent(uploaded.AttachmentId, uploaded.MediaType)
            ]);

        ChatMessage resolved = resolver.ResolveMessage("sess-int-raw", message);
        ImageBase64Content imagePart = Assert.IsType<ImageBase64Content>(resolved.Parts[1]);
        Assert.Equal(Convert.ToBase64String(payload), imagePart.Base64);
        Assert.Equal("image/jpeg", imagePart.MediaType);

        // Second resolution must fail with AttachmentNotFound (single-use RAM consumption).
        GatewayOperationException secondAttempt = Assert.Throws<GatewayOperationException>(
            () => resolver.ResolveMessage("sess-int-raw", message));
        Assert.Equal(GatewayErrorCode.AttachmentNotFound, secondAttempt.ErrorCode);
    }

    [Fact]
    public async Task PostAttachments_MultipartFormData_StreamsWithoutDiskAndReturns201()
    {
        byte[] payload = new byte[65_536];
        new Random(77).NextBytes(payload);

        using var multipart = new MultipartFormDataContent();
        using var fileContent = new ByteArrayContent(payload);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        multipart.Add(fileContent, "file", "diagram.png");

        using var request = new HttpRequestMessage(HttpMethod.Post, AttachmentEndpoints.UploadRoute)
        {
            Content = multipart
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _fixture.ServerOptions.AdminApiKey);

        using HttpResponseMessage response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        AttachmentUploadResponse? uploaded = await response.Content.ReadFromJsonAsync<AttachmentUploadResponse>();
        Assert.NotNull(uploaded);
        Assert.Equal(payload.Length, uploaded!.ByteLength);
        Assert.Equal("image/png", uploaded.MediaType);

        IAttachmentStore store = _fixture.Services.GetRequiredService<IAttachmentStore>();
        Assert.True(store.TryConsume(uploaded.AttachmentId, out StoredAttachment? stored));
        Assert.Equal(payload, stored!.Data);
    }

    [Fact]
    public async Task PostAttachments_EmptyPayload_Returns400BadRequest()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, AttachmentEndpoints.UploadRoute)
        {
            Content = new ByteArrayContent([])
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _fixture.ServerOptions.AdminApiKey);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");

        using HttpResponseMessage response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PostAttachments_ExceedingMaxAttachmentBytes_Returns413PayloadTooLarge()
    {
        byte[] oversized = new byte[AttachmentStorageOptions.DefaultMaxAttachmentBytes + 1];

        using var request = new HttpRequestMessage(HttpMethod.Post, AttachmentEndpoints.UploadRoute)
        {
            Content = new ByteArrayContent(oversized)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _fixture.ServerOptions.AdminApiKey);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        using HttpResponseMessage response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }
}