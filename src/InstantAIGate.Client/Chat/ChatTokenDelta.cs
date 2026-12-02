namespace InstantAIGate.Client.Chat;

/// <summary>
/// Per-delta view of a streaming turn preserving the wire metadata that <see cref="IChatClient"/>
/// intentionally drops for simplicity.
/// WHY A SEPARATE RECORD: consumers implementing auto-compaction or honest stop UX need the
/// termination reason and the done marker without parsing content or subscribing to the raw hub.
/// </summary>
/// <param name="Content">The text fragment of this delta; empty on the terminal marker.</param>
/// <param name="IsDone">Whether this delta terminates the turn.</param>
/// <param name="FinishReason">Server-reported termination reason (for example <c>stop</c>), or <c>null</c> on content deltas.</param>
public sealed record ChatTokenDelta(string Content, bool IsDone, string? FinishReason);
