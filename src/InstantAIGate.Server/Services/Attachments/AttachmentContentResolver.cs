namespace InstantAIGate.Server.Services.Attachments;

using System;
using System.Collections.Generic;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Exceptions;

/// <summary>
/// Default <see cref="IAttachmentContentResolver"/> that dereferences <see cref="AttachmentRefContent"/>
/// entries from <see cref="IAttachmentStore"/> in RAM.
/// WHY MATERIALIZE AT THE HUB BOUNDARY: preserves full compatibility with all existing
/// <c>IInferenceEngine</c> implementations while keeping SignalR frames free of large Base64 blobs.
/// </summary>
public sealed class AttachmentContentResolver : IAttachmentContentResolver
{
    private readonly IAttachmentStore _store;

    /// <summary>
    /// Initializes a new instance of the <see cref="AttachmentContentResolver"/> class.
    /// </summary>
    /// <param name="store">The RAM-only Claim-Check attachment store.</param>
    public AttachmentContentResolver(IAttachmentStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <inheritdoc />
    public ChatMessage ResolveMessage(string sessionId, ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Parts is null || message.Parts.Count == 0)
        {
            return message;
        }

        bool hasAttachmentRef = false;
        for (int i = 0; i < message.Parts.Count; i++)
        {
            if (message.Parts[i] is AttachmentRefContent)
            {
                hasAttachmentRef = true;
                break;
            }
        }

        if (!hasAttachmentRef)
        {
            return message;
        }

        var resolvedParts = new List<MessageContent>(message.Parts.Count);
        foreach (MessageContent part in message.Parts)
        {
            if (part is AttachmentRefContent attachmentRef)
            {
                if (string.IsNullOrWhiteSpace(attachmentRef.AttachmentId)
                    || !_store.TryConsume(attachmentRef.AttachmentId, out StoredAttachment? stored)
                    || stored is null)
                {
                    throw new GatewayOperationException(
                        sessionId,
                        GatewayErrorCode.AttachmentNotFound,
                        $"Attachment '{attachmentRef.AttachmentId}' was not found, was already consumed, or expired.");
                }

                string effectiveMediaType = string.IsNullOrWhiteSpace(attachmentRef.MediaType)
                    ? stored.MediaType
                    : attachmentRef.MediaType.Trim();

                string base64 = Convert.ToBase64String(stored.Data);
                resolvedParts.Add(new ImageBase64Content(base64, effectiveMediaType));
            }
            else
            {
                resolvedParts.Add(part);
            }
        }

        return new ChatMessage(message.Role, resolvedParts);
    }

    /// <inheritdoc />
    public IReadOnlyList<ChatMessage> ResolveMessages(string sessionId, IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0)
        {
            return messages;
        }

        List<ChatMessage>? resolved = null;
        for (int i = 0; i < messages.Count; i++)
        {
            ChatMessage original = messages[i];
            ChatMessage updated = original is null ? original! : ResolveMessage(sessionId, original);
            if (!ReferenceEquals(updated, original))
            {
                if (resolved is null)
                {
                    resolved = new List<ChatMessage>(messages.Count);
                    for (int j = 0; j < i; j++)
                    {
                        resolved.Add(messages[j]);
                    }
                }
            }

            resolved?.Add(updated);
        }

        return resolved ?? messages;
    }
}