namespace InstantAIGate.Core.Interfaces.Inference;

using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Dtos.Status;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

public interface ISessionInferenceManager
{
    Task CreateSessionAsync(SessionStartRequest request, CancellationToken ct = default);
    Task CreateSessionAsync(SessionStartRequest request, string? connectionId, CancellationToken ct = default);
    Task ReleaseSessionAsync(string sessionId, bool destroySlot = false, CancellationToken ct = default);
    void BindConnection(string sessionId, string connectionId);
    void UnbindConnection(string sessionId);
    void NotifyConnectionDisconnected(string connectionId);
    bool TryGetSessionRepoId(string sessionId, out string? repoId);
    Task<IDisposable> AcquireSessionExecutionGateAsync(string sessionId, CancellationToken ct = default);
    Task<InferenceContext> GetOrCreateContextAsync(string sessionId, CancellationToken ct = default);

    /// <summary>
    /// Registers a per-turn cancellation scope for an active session, linked with the supplied
    /// external cancellation token (such as SignalR <c>ConnectionAborted</c>).
    /// WHY: enables <see cref="CancelActiveGeneration"/> to signal graceful turn termination without
    /// acquiring the session execution gate or destroying the session KV-cache (ADR-0001 G1).
    /// </summary>
    /// <param name="sessionId">The active session identifier.</param>
    /// <param name="externalToken">External lifecycle token linked into the returned scope.</param>
    /// <returns>A disposable scope that detaches itself from the session when disposed.</returns>
    /// <exception cref="KeyNotFoundException">Thrown when <paramref name="sessionId"/> is not active.</exception>
    TurnCancellationScope BeginTurnCancellation(string sessionId, CancellationToken externalToken = default);

    /// <summary>
    /// Signals graceful cancellation of the active generation turn for the specified session.
    /// Must never acquire the session execution gate (preventing deadlocks with in-flight inference)
    /// and must never destroy the session or mutate its KV-cache (ADR-0001 G1).
    /// </summary>
    /// <param name="sessionId">The target session identifier.</param>
    /// <returns>
    /// <c>true</c> if an active turn scope was found and signaled; <c>false</c> if the session does
    /// not exist or has no active generation turn.
    /// </returns>
    bool CancelActiveGeneration(string sessionId);

    /// <summary>
    /// KV-CACHE MANAGEMENT ARCHITECTURAL SUMMARY:
    /// -------------------------------------------------------------------------------------------------------------------------
    /// Mechanism        | FlashAttention / GPU-Offload | Data Integrity Guarantee | Runtime Application Strategy
    /// -------------------------------------------------------------------------------------------------------------------------
    /// Rollback         | Fully Supported Hardware     | 100% Deterministic       | Canonical primitive for KV-checkpointing,
    /// (seq_rm p0..-1)  | (Zero-Mutation / Invariant)  | (Prefix stays pinned)    | multi-turn resets, and Map-Reduce chunks.
    /// -------------------------------------------------------------------------------------------------------------------------
    /// Shift            | NOT Supported                | Conditional / Guarded    | CPU / Plain KV-cache only. Throws
    /// (seq_rm+seq_add) | (llama_memory_can_shift=0)   | (Physical data stays)    | NotSupportedException on GPU/FA configurations.
    /// -------------------------------------------------------------------------------------------------------------------------
    /// PrefixTree Pool  | Fully Compatible             | Isolated Slots           | Radix-tree caching for shared system prompts
    ///                  |                              |                          | across concurrent sessions (zero-copy clone).
    /// -------------------------------------------------------------------------------------------------------------------------
    /// Rollbacks context memory to the specified position by removing the KV-cache suffix [targetTokenPosition, PastTokens).
    /// Guarantees prefix immutability under both CPU and GPU/FlashAttention execution modes.
    /// </summary>
    /// <param name="sessionId">The unique stateful session identifier.</param>
    /// <param name="targetTokenPosition">Target past token count (must be less than or equal to current PastTokens).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if targetTokenPosition is negative or exceeds PastTokens.</exception>
    Task RollbackToPositionAsync(string sessionId, int targetTokenPosition, CancellationToken ct = default);

    /// <summary>
    /// Evicts an intermediate KV memory range and shifts the remaining suffix backward.
    /// <para>
    /// <b>PHYSICS NOTICE &amp; FAIL-SAFE GUARD:</b> When FlashAttention is enabled or GPU offloading is active,
    /// <c>llama.cpp</c> utilizes a unified flat KV buffer where physical memory cells cannot be shifted (<c>can_shift == false</c>).
    /// Invoking shift under these profiles silently corrupts the context or invalidates the cache.
    /// This method enforces a pre-flight guard check via <see cref="IBackendFacade.CanShiftContextMemory"/> and will throw
    /// <see cref="NotSupportedException"/> if hardware shift is unsupported. Callers must fall back to rollback and re-decode.
    /// </para>
    /// </summary>
    /// <param name="sessionId">The unique stateful session identifier.</param>
    /// <param name="startPos">The starting token offset of the range to remove.</param>
    /// <param name="count">The number of tokens to remove from the range.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="NotSupportedException">Thrown when physical KV-cache shifting is rejected by native backend.</exception>
    Task ShiftMemoryRangeAsync(string sessionId, int startPos, int count, CancellationToken ct = default);

    void UpdatePastTokensCount(string sessionId, int count);
    void AppendSessionTokens(string sessionId, int[] tokens);
    int[] GetSessionPrefixTokens(string sessionId);
    int GetPastTokensCount(string sessionId);

    /// <summary>
    /// Updates the last-known performance metrics (TPS) for a session.
    /// Called by the inference engine during prompt evaluation and token generation.
    /// </summary>
    void UpdateSessionPerformance(string sessionId, double promptTps, double evalTps);

    /// <summary>
    /// Returns a thread-safe, immutable snapshot of all active and grace-period sessions
    /// for dashboard telemetry. Does not block the generation pipeline.
    /// </summary>
    IReadOnlyList<SessionTelemetryDto> GetSessionsTelemetry();
}
