namespace InstantAIGate.Core.Dtos.Attachments;

using System;

/// <summary>
/// Wire response returned by <c>POST /api/attachments</c> after staging a binary attachment
/// in server RAM under the Claim-Check pattern.
/// </summary>
/// <param name="AttachmentId">Cryptographically random identifier referenced by <c>AttachmentRefContent</c>.</param>
/// <param name="ByteLength">Exact payload size stored in RAM, in bytes.</param>
/// <param name="MediaType">Normalized MIME media type recorded for the attachment.</param>
/// <param name="ExpiresAtUtc">UTC timestamp after which the server evicts the unconsumed attachment.</param>
public sealed record AttachmentUploadResponse(
    string AttachmentId,
    long ByteLength,
    string MediaType,
    DateTimeOffset ExpiresAtUtc);