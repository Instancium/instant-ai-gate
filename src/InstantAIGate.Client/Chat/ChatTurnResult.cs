namespace InstantAIGate.Client.Chat;

/// <summary>
/// Buffered outcome of a single turn including diagnostics unavailable from
/// <see cref="IChatClient.CompleteAsync"/>.
/// WHY PAST TOKENS HERE: the gateway push contract carries no token accounting, so the count is
/// read once after the turn via GetSessionTokenCount; exposing it lets consumers track KV-cache
/// growth and trigger compaction policies without touching the hub directly.
/// </summary>
/// <param name="Text">The full aggregated assistant text.</param>
/// <param name="FinishReason">Server-reported termination reason, or <c>null</c> when absent.</param>
/// <param name="PastTokens">Cached token count observed for the session after the turn sealed.</param>
public sealed record ChatTurnResult(string Text, string? FinishReason, int PastTokens);
