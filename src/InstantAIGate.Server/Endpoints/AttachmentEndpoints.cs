namespace InstantAIGate.Server.Endpoints;

using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Core.Dtos.Attachments;
using InstantAIGate.Server.Configuration;
using InstantAIGate.Server.Services.Attachments;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

/// <summary>
/// Minimal API endpoints for Claim-Check binary attachment uploads (<c>POST /api/attachments</c>).
/// WHY STREAMING WITHOUT IFormFile: ASP.NET Core <c>ReadFormAsync</c> buffers files larger than
/// 32 KB to temporary disk files. Using <see cref="MultipartReader"/> and bounded <see cref="MemoryStream"/>
/// reads guarantees zero disk writes for Incognito (RAM-Only) compliance.
/// </summary>
public static class AttachmentEndpoints
{
    /// <summary>
    /// Route template for staging binary attachments.
    /// </summary>
    public const string UploadRoute = "/api/attachments";

    private const int ReadChunkSize = 65_536;
    private const long MultipartFramingOverheadBytes = 65_536;
    private const string DefaultMediaType = "application/octet-stream";

    /// <summary>
    /// Maps the authenticated RAM-only attachment upload endpoint.
    /// </summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <returns>The mapped endpoint convention builder.</returns>
    public static IEndpointConventionBuilder MapAttachmentEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        return endpoints
            .MapPost(UploadRoute, HandleUploadAsync)
            .RequireAuthorization("GatewayUser")
            .DisableAntiforgery();
    }

    private static async Task<IResult> HandleUploadAsync(
        HttpContext httpContext,
        IAttachmentStore store,
        IOptions<AttachmentStorageOptions> optionsAccessor,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        AttachmentStorageOptions options = optionsAccessor.Value;
        ILogger logger = loggerFactory.CreateLogger("InstantAIGate.Server.Endpoints.AttachmentEndpoints");

        httpContext.Response.Headers.CacheControl = "no-store";

        // Align Kestrel request ceiling with configured MaxAttachmentBytes (+ framing overhead for multipart).
        IHttpMaxRequestBodySizeFeature? bodySizeFeature = httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySizeFeature is { IsReadOnly: false })
        {
            long desiredCeiling = options.MaxAttachmentBytes + MultipartFramingOverheadBytes;
            if (bodySizeFeature.MaxRequestBodySize is null || bodySizeFeature.MaxRequestBodySize < desiredCeiling)
            {
                bodySizeFeature.MaxRequestBodySize = desiredCeiling;
            }
        }

        string? rawContentType = httpContext.Request.ContentType;
        MediaTypeHeaderValue? parsedContentType = null;
        if (!string.IsNullOrWhiteSpace(rawContentType)
            && !MediaTypeHeaderValue.TryParse(rawContentType, out parsedContentType))
        {
            return Results.BadRequest(new { error = "Malformed Content-Type header." });
        }

        bool isMultipart = parsedContentType is not null
            && parsedContentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase);

        (byte[]? Data, string MediaType, IResult? ErrorResult) readResult = isMultipart
            ? await ReadMultipartAttachmentAsync(httpContext.Request, parsedContentType!, options.MaxAttachmentBytes, cancellationToken)
                .ConfigureAwait(false)
            : await ReadRawAttachmentAsync(httpContext.Request, parsedContentType, options.MaxAttachmentBytes, cancellationToken)
                .ConfigureAwait(false);

        if (readResult.ErrorResult is not null)
        {
            return readResult.ErrorResult;
        }

        byte[] payload = readResult.Data!;
        AttachmentStoreResult storeResult = store.TryStore(payload, readResult.MediaType);

        if (!storeResult.Succeeded || storeResult.Attachment is null)
        {
            return storeResult.Failure switch
            {
                AttachmentStoreFailure.EmptyPayload =>
                    Results.BadRequest(new { error = "Attachment payload must not be empty." }),
                AttachmentStoreFailure.AttachmentTooLarge =>
                    Results.Json(
                        new { error = $"Attachment exceeds the maximum permitted size of {options.MaxAttachmentBytes} bytes." },
                        statusCode: StatusCodes.Status413PayloadTooLarge),
                AttachmentStoreFailure.PoolCapacityExceeded =>
                    Results.Json(
                        new { error = "Server RAM attachment staging pool is at capacity. Retry after active turns complete." },
                        statusCode: StatusCodes.Status507InsufficientStorage),
                _ =>
                    Results.StatusCode(StatusCodes.Status500InternalServerError)
            };
        }

        StoredAttachment stored = storeResult.Attachment;
        logger.LogDebug(
            "Staged RAM attachment {AttachmentId} ({ByteLength} bytes, {MediaType}, expires {ExpiresAtUtc:O}). Pool: {PoolBytes} bytes.",
            stored.AttachmentId,
            stored.Data.Length,
            stored.MediaType,
            stored.ExpiresAtUtc,
            store.CurrentTotalBytes);

        var response = new AttachmentUploadResponse(
            stored.AttachmentId,
            stored.Data.Length,
            stored.MediaType,
            stored.ExpiresAtUtc);

        return Results.Created($"{UploadRoute}/{stored.AttachmentId}", response);
    }

    private static async Task<(byte[]? Data, string MediaType, IResult? ErrorResult)> ReadRawAttachmentAsync(
        HttpRequest request,
        MediaTypeHeaderValue? contentType,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength is long contentLength && contentLength > maxBytes)
        {
            return (null, DefaultMediaType, Results.Json(
                new { error = $"Attachment exceeds the maximum permitted size of {maxBytes} bytes." },
                statusCode: StatusCodes.Status413PayloadTooLarge));
        }

        string mediaType = contentType?.MediaType.HasValue == true
            ? contentType.MediaType.Value!
            : DefaultMediaType;

        (byte[]? bytes, bool tooLarge) = await ReadBoundedStreamAsync(request.Body, maxBytes, cancellationToken)
            .ConfigureAwait(false);

        if (tooLarge)
        {
            return (null, mediaType, Results.Json(
                new { error = $"Attachment exceeds the maximum permitted size of {maxBytes} bytes." },
                statusCode: StatusCodes.Status413PayloadTooLarge));
        }

        if (bytes is null || bytes.Length == 0)
        {
            return (null, mediaType, Results.BadRequest(new { error = "Attachment payload must not be empty." }));
        }

        return (bytes, mediaType, null);
    }

    private static async Task<(byte[]? Data, string MediaType, IResult? ErrorResult)> ReadMultipartAttachmentAsync(
        HttpRequest request,
        MediaTypeHeaderValue contentType,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        string? boundary = HeaderUtilities.RemoveQuotes(contentType.Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary))
        {
            return (null, DefaultMediaType, Results.BadRequest(new { error = "Missing multipart/form-data boundary." }));
        }

        var reader = new MultipartReader(boundary, request.Body);
        MultipartSection? section;

        try
        {
            while ((section = await reader.ReadNextSectionAsync(cancellationToken).ConfigureAwait(false)) is not null)
            {
                bool hasDisposition = ContentDispositionHeaderValue.TryParse(
                    section.ContentDisposition,
                    out ContentDispositionHeaderValue? disposition);

                bool isFileSection = hasDisposition
                    && disposition is not null
                    && (!string.IsNullOrEmpty(disposition.FileName.Value)
                        || !string.IsNullOrEmpty(disposition.FileNameStar.Value)
                        || disposition.Name.Equals("file", StringComparison.OrdinalIgnoreCase)
                        || disposition.Name.Equals("attachment", StringComparison.OrdinalIgnoreCase));

                if (!isFileSection)
                {
                    continue;
                }

                string mediaType = DefaultMediaType;
                if (!string.IsNullOrWhiteSpace(section.ContentType)
                    && MediaTypeHeaderValue.TryParse(section.ContentType, out MediaTypeHeaderValue? sectionMedia)
                    && sectionMedia.MediaType.HasValue)
                {
                    mediaType = sectionMedia.MediaType.Value!;
                }

                (byte[]? bytes, bool tooLarge) = await ReadBoundedStreamAsync(section.Body, maxBytes, cancellationToken)
                    .ConfigureAwait(false);

                if (tooLarge)
                {
                    return (null, mediaType, Results.Json(
                        new { error = $"Attachment exceeds the maximum permitted size of {maxBytes} bytes." },
                        statusCode: StatusCodes.Status413PayloadTooLarge));
                }

                if (bytes is null || bytes.Length == 0)
                {
                    return (null, mediaType, Results.BadRequest(new { error = "Uploaded multipart file section is empty." }));
                }

                return (bytes, mediaType, null);
            }
        }
        catch (InvalidDataException ex)
        {
            return (null, DefaultMediaType, Results.BadRequest(new { error = $"Invalid multipart payload: {ex.Message}" }));
        }

        return (null, DefaultMediaType, Results.BadRequest(
            new { error = "No file section found in multipart/form-data request." }));
    }

    private static async Task<(byte[]? Data, bool TooLarge)> ReadBoundedStreamAsync(
        Stream source,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ReadChunkSize);
        try
        {
            using var memory = new MemoryStream();
            long totalRead = 0;

            while (true)
            {
                int bytesRead = await source.ReadAsync(buffer.AsMemory(0, ReadChunkSize), cancellationToken)
                    .ConfigureAwait(false);

                if (bytesRead == 0)
                {
                    break;
                }

                totalRead += bytesRead;
                if (totalRead > maxBytes)
                {
                    return (null, true);
                }

                memory.Write(buffer, 0, bytesRead);
            }

            return (memory.ToArray(), false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}