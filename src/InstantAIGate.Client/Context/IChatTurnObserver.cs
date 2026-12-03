namespace InstantAIGate.Client.Context;

using InstantAIGate.Core.Dtos.Inference;

/// <summary>
/// Optional strategy hook receiving the message a turn is about to evaluate.
/// WHY: <see cref="IChatContextStrategy"/> hooks expose only the session scope, so a strategy
/// cannot observe turn content. Context surgery on FlashAttention or GPU-offload profiles must
/// roll back to the pinned prefix and re-decode the retained turns, and the Data Plane exposes
/// neither turn boundaries nor turn text. The chat client therefore hands the message to
/// strategies that need to retain it; strategies without this hook are unaffected.
/// </summary>
internal interface IChatTurnObserver
{
    /// <summary>
    /// Records the message for the turn that is about to be prepared and sealed.
    /// </summary>
    /// <param name="message">The multimodal or text message the turn will evaluate.</param>
    void OnTurnStarting(ChatMessage message);
}
