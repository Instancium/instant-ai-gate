namespace InstantAIGate.Core.Dtos.Inference;

/// <summary>
/// Represents a lightweight Claim-Check reference to a binary attachment uploaded over HTTP
/// (<c>POST /api/attachments</c>) and staged in server RAM until consumed by inference or TTL expiry.
/// WHY: avoids Base64 bloat (+33%), LOH pressure, and SignalR WebSocket Head-of-Line blocking for
/// multimodal payloads while keeping SignalR as the unified control and streaming bus.
/// </summary>
/// <param name="AttachmentId">Opaque server-issued identifier returned by the attachment upload endpoint.</param>
/// <param name="MediaType">MIME media type of the referenced payload (for example <c>image/jpeg</c>).</param>
public sealed record AttachmentRefContent(string AttachmentId, string MediaType) : MessageContent("attachment_ref");