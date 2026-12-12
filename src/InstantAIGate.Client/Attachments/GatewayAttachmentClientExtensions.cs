namespace InstantAIGate.Client.Attachments;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Core.Dtos.Inference;

/// <summary>
/// Convenience helpers building Claim-Check <see cref="ChatMessage"/> payloads from raw binary
/// attachments so callers can dispatch multimodal turns without manually managing upload IDs.
/// </summary>
public static class GatewayAttachmentClientExtensions
{
    /// <summary>
    /// Stages each attachment (respecting <see cref="Configuration.GatewayOptions.InlineAttachmentThresholdBytes"/>)
    /// and constructs a multimodal <see cref="ChatMessage"/> ready for <see cref="Chat.IChatClient"/>.
    /// </summary>
    /// <param name="client">The Claim-Check attachment client.</param>
    /// <param name="role">Message role (for example <c>user</c>).</param>
    /// <param name="text">Optional text prompt accompanying the attachments.</param>
    /// <param name="attachments">Ordered binary attachments to include in the message.</param>
    /// <param name="cancellationToken">A token to cancel pending HTTP uploads.</param>
    /// <returns>A wire-ready <see cref="ChatMessage"/> containing text and attachment parts.</returns>
    public static async Task<ChatMessage> PrepareMessageAsync(
        this IGatewayAttachmentClient client,
        string role,
        string? text,
        IReadOnlyList<BinaryAttachment> attachments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentNullException.ThrowIfNull(attachments);

        if (attachments.Count == 0)
        {
            return new ChatMessage(role, text ?? string.Empty);
        }

        var parts = new List<MessageContent>(attachments.Count + (string.IsNullOrEmpty(text) ? 0 : 1));
        if (!string.IsNullOrEmpty(text))
        {
            parts.Add(new TextContent(text));
        }

        for (int i = 0; i < attachments.Count; i++)
        {
            BinaryAttachment attachment = attachments[i];
            MessageContent part = await client
                .PrepareAttachmentPartAsync(attachment.Data, attachment.MediaType, cancellationToken)
                .ConfigureAwait(false);
            parts.Add(part);
        }

        return new ChatMessage(role, parts);
    }
}