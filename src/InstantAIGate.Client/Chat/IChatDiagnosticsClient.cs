namespace InstantAIGate.Client.Chat;

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Core.Dtos.Inference;

/// <summary>
/// Optional per-turn diagnostics surface implemented by clients that can expose wire-level
/// termination metadata.
/// WHY A SEPARATE CONTRACT: <see cref="IChatClient"/> stays minimal and stable for simple consumers,
/// while advanced consumers (auto-compaction, UX stop reasons, KV budget tracking) opt in through
/// a capability check instead of a breaking interface change.
/// </summary>
public interface IChatDiagnosticsClient
{
    /// <summary>
    /// Gets the unique gateway session identifier bound to this client instance.
    /// </summary>
    string SessionId { get; }

    /// <summary>
    /// Streams every delta of a turn including the terminal marker with its finish reason.
    /// </summary>
    /// <param name="message">The multimodal or text chat message to evaluate.</param>
    /// <param name="cancellationToken">A token to cancel the streaming request.</param>
    /// <returns>An asynchronous stream of detailed deltas ending with the IsDone marker.</returns>
    IAsyncEnumerable<ChatTokenDelta> StreamDetailedAsync(ChatMessage message, CancellationToken cancellationToken = default);

    /// <summary>
    /// Buffers a turn and reports its text, termination reason, and post-turn cached token count.
    /// WHY AN EXTRA READ: PastTokens requires one GetSessionTokenCount round-trip after the turn
    /// seals; this is the single documented additional RPC of the diagnostics contract.
    /// </summary>
    /// <param name="message">The multimodal or text chat message to evaluate.</param>
    /// <param name="cancellationToken">A token to cancel the request.</param>
    /// <returns>The aggregated turn result with diagnostics.</returns>
    Task<ChatTurnResult> CompleteDetailedAsync(ChatMessage message, CancellationToken cancellationToken = default);
}
