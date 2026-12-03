namespace InstantAIGate.Client.Context;

using InstantAIGate.Core.Dtos.Inference;

/// <summary>
/// Optional strategy hooks receiving the content of a turn as it is evaluated.
/// WHY: <see cref="IChatContextStrategy"/> hooks expose only the session scope, so a strategy
/// cannot observe turn content. Context surgery needs that content: compaction distills the
/// conversation, and the Data Plane exposes neither turn boundaries nor turn text. The chat
/// client therefore hands both sides of a turn to strategies that need to retain them;
/// strategies without this hook are unaffected.
/// </summary>
internal interface IChatTurnObserver
{
    /// <summary>
    /// Records the message for the turn that is about to be prepared and sealed.
    /// </summary>
    /// <param name="message">The multimodal or text message the turn will evaluate.</param>
    void OnTurnStarting(ChatMessage message);

    /// <summary>
    /// Records the assistant text produced by the turn, before the turn is sealed.
    /// WHY BEFORE SEAL: the response must be paired with the token span the seal is about to
    /// record. A failed turn never reports completion, so its response stays unknown and
    /// surgery must refuse to distill it rather than fabricate content.
    /// </summary>
    /// <param name="assistantText">The full aggregated assistant response of the turn.</param>
    void OnTurnCompleted(string assistantText);
}
