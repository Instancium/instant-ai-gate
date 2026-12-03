namespace InstantAIGate.Client.Context;

using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Capability contract for mutating a retained session's KV-cache without recreating the chat
/// client, covering sliding-window trim, distillation-based compaction, and full reset.
/// WHY A SEPARATE CONTRACT: surgery requires a client-maintained token ledger and hardware-aware
/// mechanism selection that the minimal <see cref="Chat.IChatClient"/> deliberately does not carry;
/// consumers opt in through a capability check instead of a breaking interface change.
/// </summary>
public interface IChatContextSurgery
{
    /// <summary>
    /// Removes older conversation turns while preserving the system prefix and the most recent
    /// <paramref name="keepRecentTurns"/> turns, selecting Shift on CPU profiles and
    /// RollbackRedecode on FlashAttention / GPU-offload profiles.
    /// </summary>
    /// <param name="keepRecentTurns">Number of most recent turns to retain; must be non-negative.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The verified surgery outcome.</returns>
    Task<ContextSurgeryResult> TrimAsync(int keepRecentTurns, CancellationToken cancellationToken = default);

    /// <summary>
    /// Distills the retained conversation into a compact summary via the existing Map-Reduce
    /// pipeline, then recreates the session and re-warms the system prefix.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The verified surgery outcome.</returns>
    Task<ContextSurgeryResult> CompactAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Destroys the session KV-cache entirely, resetting the cached token count to zero.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The verified surgery outcome.</returns>
    Task<ContextSurgeryResult> NukeAsync(CancellationToken cancellationToken = default);
}
