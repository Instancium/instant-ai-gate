namespace InstantAIGate.Client.Attachments;

using System;

/// <summary>
/// Represents an in-memory binary attachment prepared by an application consumer for
/// transparent Claim-Check upload or inline threshold fallback.
/// </summary>
/// <param name="Data">Raw binary payload bytes.</param>
/// <param name="MediaType">MIME media type of the payload (for example <c>image/jpeg</c> or <c>image/png</c>).</param>
public readonly record struct BinaryAttachment(ReadOnlyMemory<byte> Data, string MediaType);