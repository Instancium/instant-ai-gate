namespace InstantAIGate.Server.Services.Attachments;

using System.Collections.Generic;
using InstantAIGate.Core.Dtos.Inference;

/// <summary>
/// Resolves <see cref="AttachmentRefContent"/> placeholders in incoming chat messages into
/// concrete in-memory media content before invoking the inference engine.
/// </summary>
public interface IAttachmentContentResolver
{
    /// <summary>
    /// Resolves any <see cref="AttachmentRefContent"/> parts in <paramref name="message"/>.
    /// Returns the original instance untouched when no attachment references are present.
    /// </summary>
    /// <param name="sessionId">Owning session identifier for structured error reporting.</param>
    /// <param name="message">The incoming chat message.</param>
    /// <returns>A message with all attachment references materialized from RAM.</returns>
    ChatMessage ResolveMessage(string sessionId, ChatMessage message);

    /// <summary>
    /// Resolves any <see cref="AttachmentRefContent"/> parts across a sequence of messages.
    /// Returns the original list untouched when no attachment references are present.
    /// </summary>
    /// <param name="sessionId">Owning session identifier for structured error reporting.</param>
    /// <param name="messages">The incoming ordered chat messages.</param>
    /// <returns>Messages with all attachment references materialized from RAM.</returns>
    IReadOnlyList<ChatMessage> ResolveMessages(string sessionId, IReadOnlyList<ChatMessage> messages);
}