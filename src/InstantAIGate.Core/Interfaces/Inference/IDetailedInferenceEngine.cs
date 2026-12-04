namespace InstantAIGate.Core.Interfaces.Inference;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using System.Collections.Generic;
using System.Threading;

/// <summary>
/// Optional capability contract for inference engines that expose wire-level stream metadata
/// (terminal markers and accurate finish reasons such as <c>stop</c>, <c>length</c>, or
/// <c>repetition_loop</c>).
/// WHY A SEPARATE CONTRACT: keeps <see cref="IInferenceEngine"/> binary- and source-compatible
/// for existing consumers and mocks while allowing <c>GatewayHub</c> to stop masking context
/// exhaustion as a normal stop.
/// </summary>
public interface IDetailedInferenceEngine
{
    /// <summary>
    /// Streams generated token deltas together with the authoritative terminal marker carrying
    /// the real termination reason.
    /// </summary>
    /// <param name="sessionId">The active session identifier.</param>
    /// <param name="deltaMessage">The incremental chat message to evaluate.</param>
    /// <param name="overrideSettings">Optional per-turn inference parameter overrides.</param>
    /// <param name="ct">A token to cancel generation.</param>
    /// <returns>An asynchronous stream of token deltas ending with an <c>IsDone</c> marker.</returns>
    IAsyncEnumerable<SessionTokenDelta> StreamDeltaEventsAsync(
        string sessionId,
        ChatMessage deltaMessage,
        InferenceSettings? overrideSettings = null,
        CancellationToken ct = default);
}