namespace InstantAIGate.Client.Attachments;

using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Configuration;
using InstantAIGate.Core.Dtos.Attachments;
using InstantAIGate.Core.Dtos.Inference;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

/// <summary>
/// Default HTTP-backed <see cref="IGatewayAttachmentClient"/> uploading raw binary payloads to
/// <c>POST /api/attachments</c> with Bearer authentication and zero-copy <see cref="ReadOnlyMemoryContent"/>.
/// </summary>
public sealed class GatewayAttachmentClient : IGatewayAttachmentClient, IDisposable
{
    private const string DefaultMediaType = "application/octet-stream";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly GatewayOptions _options;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="GatewayAttachmentClient"/> class with a managed
    /// internal <see cref="HttpClient"/> using pooled connection lifetime rotation.
    /// </summary>
    /// <param name="options">Validated gateway configuration options.</param>
    [ActivatorUtilitiesConstructor]
    public GatewayAttachmentClient(IOptions<GatewayOptions> options)
        : this(options, httpClient: null, ownsHttpClient: true)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="GatewayAttachmentClient"/> class using a
    /// caller-supplied <see cref="HttpClient"/> (for example, custom handlers or <c>TestServer</c>).
    /// The caller retains ownership of <paramref name="httpClient"/>.
    /// </summary>
    /// <param name="options">Validated gateway configuration options.</param>
    /// <param name="httpClient">Pre-configured HTTP client used for attachment uploads.</param>
    public GatewayAttachmentClient(IOptions<GatewayOptions> options, HttpClient httpClient)
        : this(options, httpClient ?? throw new ArgumentNullException(nameof(httpClient)), ownsHttpClient: false)
    {
    }

    private GatewayAttachmentClient(
        IOptions<GatewayOptions> options,
        HttpClient? httpClient,
        bool ownsHttpClient)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = ownsHttpClient;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            };
            _httpClient = new HttpClient(handler, disposeHandler: true);
            _ownsHttpClient = true;
        }
    }

    /// <inheritdoc />
    public async Task<AttachmentUploadResponse> UploadAsync(
        ReadOnlyMemory<byte> data,
        string mediaType,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (data.IsEmpty)
        {
            throw new ArgumentException("Attachment payload must not be empty.", nameof(data));
        }

        string normalizedMediaType = NormalizeMediaType(mediaType);
        using var content = new ReadOnlyMemoryContent(data);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(normalizedMediaType);

        return await SendUploadRequestAsync(content, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<AttachmentUploadResponse> UploadAsync(
        Stream content,
        string mediaType,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(content);
        if (!content.CanRead)
        {
            throw new ArgumentException("Attachment stream must be readable.", nameof(content));
        }

        string normalizedMediaType = NormalizeMediaType(mediaType);
        using var streamContent = new StreamContent(content);
        streamContent.Headers.ContentType = MediaTypeHeaderValue.Parse(normalizedMediaType);

        return await SendUploadRequestAsync(streamContent, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<MessageContent> PrepareAttachmentPartAsync(
        ReadOnlyMemory<byte> data,
        string mediaType,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (data.IsEmpty)
        {
            throw new ArgumentException("Attachment payload must not be empty.", nameof(data));
        }

        string normalizedMediaType = NormalizeMediaType(mediaType);
        if (_options.InlineAttachmentThresholdBytes > 0
            && data.Length <= _options.InlineAttachmentThresholdBytes)
        {
            return new ImageBase64Content(Convert.ToBase64String(data.Span), normalizedMediaType);
        }

        AttachmentUploadResponse uploaded = await UploadAsync(data, normalizedMediaType, cancellationToken)
            .ConfigureAwait(false);

        return new AttachmentRefContent(uploaded.AttachmentId, uploaded.MediaType);
    }

    /// <inheritdoc />
    public async Task<AttachmentRefContent> PrepareAttachmentPartAsync(
        Stream content,
        string mediaType,
        CancellationToken cancellationToken = default)
    {
        AttachmentUploadResponse uploaded = await UploadAsync(content, mediaType, cancellationToken)
            .ConfigureAwait(false);

        return new AttachmentRefContent(uploaded.AttachmentId, uploaded.MediaType);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private async Task<AttachmentUploadResponse> SendUploadRequestAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        Uri uploadUrl = _options.GetAttachmentsUrl();
        using var request = new HttpRequestMessage(HttpMethod.Post, uploadUrl)
        {
            Content = content
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);

        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            string detail = string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase ?? "Unknown error" : body;
            throw new HttpRequestException(
                $"Attachment upload to '{uploadUrl}' failed with HTTP {(int)response.StatusCode} ({response.StatusCode}): {detail}",
                inner: null,
                statusCode: response.StatusCode);
        }

        AttachmentUploadResponse? payload = await response.Content
            .ReadFromJsonAsync<AttachmentUploadResponse>(JsonOptions, cancellationToken)
            .ConfigureAwait(false);

        if (payload is null || string.IsNullOrWhiteSpace(payload.AttachmentId))
        {
            throw new InvalidOperationException(
                $"Attachment upload to '{uploadUrl}' succeeded but returned an empty or invalid response payload.");
        }

        return payload;
    }

    private static string NormalizeMediaType(string mediaType) =>
        string.IsNullOrWhiteSpace(mediaType) ? DefaultMediaType : mediaType.Trim();
}