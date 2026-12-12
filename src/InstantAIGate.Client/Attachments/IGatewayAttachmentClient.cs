namespace InstantAIGate.Client.Attachments;

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Core.Dtos.Attachments;
using InstantAIGate.Core.Dtos.Inference;

/// <summary>
/// HTTP Claim-Check client staging binary attachments in server RAM (<c>POST /api/attachments</c>)
/// so multimodal SignalR frames carry only lightweight <see cref="AttachmentRefContent"/> references.
/// </summary>
public interface IGatewayAttachmentClient
{
    /// <summary>
    /// Uploads an in-memory binary payload directly to the server's RAM-only attachment pool.
    /// </summary>
    /// <param name="data">Raw attachment bytes (must be non-empty).</param>
    /// <param name="mediaType">MIME media type of the payload (for example <c>image/jpeg</c>).</param>
    /// <param name="cancellationToken">A token to cancel the HTTP upload.</param>
    /// <returns>Metadata including the server-issued <c>AttachmentId</c> and expiration timestamp.</returns>
    Task<AttachmentUploadResponse> UploadAsync(
        ReadOnlyMemory<byte> data,
        string mediaType,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams a binary payload directly to the server's RAM-only attachment pool without
    /// buffering the entire payload on the client.
    /// </summary>
    /// <param name="content">Readable stream containing the attachment payload.</param>
    /// <param name="mediaType">MIME media type of the payload (for example <c>image/png</c>).</param>
    /// <param name="cancellationToken">A token to cancel the HTTP upload.</param>
    /// <returns>Metadata including the server-issued <c>AttachmentId</c> and expiration timestamp.</returns>
    Task<AttachmentUploadResponse> UploadAsync(
        Stream content,
        string mediaType,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Prepares a <see cref="MessageContent"/> part for SignalR transmission.
    /// Payloads at or below <see cref="Configuration.GatewayOptions.InlineAttachmentThresholdBytes"/>
    /// (when configured above zero) are returned as inline <see cref="ImageBase64Content"/>;
    /// larger payloads are uploaded over HTTP and returned as <see cref="AttachmentRefContent"/>.
    /// </summary>
    /// <param name="data">Raw attachment bytes (must be non-empty).</param>
    /// <param name="mediaType">MIME media type of the payload.</param>
    /// <param name="cancellationToken">A token to cancel the upload if HTTP staging is used.</param>
    /// <returns>A wire-ready <see cref="MessageContent"/> part.</returns>
    Task<MessageContent> PrepareAttachmentPartAsync(
        ReadOnlyMemory<byte> data,
        string mediaType,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams an attachment over HTTP Claim-Check and returns a lightweight
    /// <see cref="AttachmentRefContent"/> ready for SignalR transmission.
    /// </summary>
    /// <param name="content">Readable stream containing the attachment payload.</param>
    /// <param name="mediaType">MIME media type of the payload.</param>
    /// <param name="cancellationToken">A token to cancel the HTTP upload.</param>
    /// <returns>An <see cref="AttachmentRefContent"/> referencing the staged server RAM entry.</returns>
    Task<AttachmentRefContent> PrepareAttachmentPartAsync(
        Stream content,
        string mediaType,
        CancellationToken cancellationToken = default);
}