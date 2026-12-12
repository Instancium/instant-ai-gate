namespace InstantAIGate.Core.Interfaces.Hub;

using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Status;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

/// <summary>
/// Defines the server-side hub contract exposed to remote clients (Data Plane).
/// Facilitates session lifecycle, chat streaming, graceful cancellation, deterministic KV-cache
/// prefill, embeddings, hardware headroom observation, and model pool discovery.
/// Requires 'GatewayUser' policy.
/// </summary>
public interface IGatewayHub
{
    /// <summary>
    /// Creates or resumes a stateful chat session bound to a specific model in the VRAM pool.
    /// </summary>
    /// <param name="sessionId">The unique identifier for the session.</param>
    /// <param name="repoId">The target model ID. If empty, the primary generative model is used.</param>
    Task JoinSession(string sessionId, string repoId);

    /// <summary>
    /// Soft-releases the session, clearing its KV-cache and returning the native context to the model's pool.
    /// </summary>
    /// <param name="sessionId">The unique identifier for the session.</param>
    Task LeaveSession(string sessionId);

    /// <summary>
    /// Hard-destroys the session, permanently freeing the native context slot from VRAM.
    /// </summary>
    /// <param name="sessionId">The unique identifier for the session.</param>
    Task DestroySession(string sessionId);

    /// <summary>
    /// Submits a prompt delta and initiates token streaming for the specified session.
    /// </summary>
    /// <param name="sessionId">The unique identifier for the session.</param>
    /// <param name="deltaMessage">The multimodal chat message to process.</param>
    Task SendPromptDelta(string sessionId, ChatMessage deltaMessage);

    /// <summary>
    /// Requests graceful cancellation of the currently active generation turn for the specified session.
    /// WHY: allows a consumer "Stop" action to halt native decoding immediately without tearing down
    /// the session slot or discarding its KV-cache (ADR-0001 G1). Safe to invoke concurrently with an
    /// in-flight <see cref="SendPromptDelta"/> call on the same SignalR connection.
    /// </summary>
    /// <param name="sessionId">The unique identifier for the session whose active turn should stop.</param>
    Task CancelGeneration(string sessionId);

    /// <summary>
    /// Truncates the session KV-cache to a specific token boundary.
    /// </summary>
    /// <param name="sessionId">The unique identifier for the session.</param>
    /// <param name="targetPosition">The token index to rollback to.</param>
    Task RollbackSession(string sessionId, int targetPosition);

    /// <summary>
    /// Applies a sliding-window eviction to the session KV-cache, preserving the system prefix.
    /// </summary>
    /// <param name="sessionId">The unique identifier for the session.</param>
    /// <param name="startPos">The starting token offset to remove.</param>
    /// <param name="count">The number of tokens to remove.</param>
    Task ShiftSessionCache(string sessionId, int startPos, int count);

    /// <summary>
    /// Performs pure KV-cache prefill for the supplied sequence of chat messages without sampling
    /// or generating assistant tokens.
    /// WHY: provides the atomic server primitive required by client-orchestrated rollback-and-re-decode
    /// under FlashAttention / GPU offload profiles where physical KV shifting is unsupported
    /// (ADR-0001 G3). The server performs no implicit rollback or history mutation.
    /// </summary>
    /// <param name="sessionId">The unique identifier for the session.</param>
    /// <param name="messages">The ordered messages to format (without assistant generation prompt) and prefill.</param>
    Task DecodeSessionMessages(string sessionId, IReadOnlyList<ChatMessage> messages);

    /// <summary>
    /// Retrieves the current token count (PastTokens) stored in the session's KV-cache.
    /// </summary>
    /// <param name="sessionId">The unique identifier for the session.</param>
    /// <returns>The number of tokens currently cached.</returns>
    Task<int> GetSessionTokenCount(string sessionId);

    /// <summary>
    /// Retrieves an immutable point-in-time snapshot of the gateway's operational state.
    /// </summary>
    /// <returns>The detailed operational status.</returns>
    Task<GatewayStatusDetails> GetGatewayStatus();

    /// <summary>
    /// Retrieves hardware and configuration details for the primary active chat model.
    /// </summary>
    /// <returns>Details of the primary active model.</returns>
    Task<NativeModelDetails> GetActiveModelDetailsAsync();

    /// <summary>
    /// Retrieves details for all models currently loaded and ready in the VRAM pool.
    /// </summary>
    /// <returns>A collection of native model details.</returns>
    Task<IEnumerable<NativeModelDetails>> GetLoadedModelsDetailsAsync();

    /// <summary>
    /// Retrieves live read-only GPU VRAM and host RAM headroom plus pressure warnings on the Data Plane.
    /// WHY DATA PLANE: enables clients to warn users and manage their own context/image budgets
    /// without requiring Admin Plane credentials.
    /// </summary>
    /// <returns>The current <see cref="GatewayResourceHeadroom"/> snapshot.</returns>
    Task<GatewayResourceHeadroom> GetResourceHeadroomAsync() =>
        throw new NotSupportedException($"'{GetType().FullName}' does not implement {nameof(GetResourceHeadroomAsync)}.");

    /// <summary>
    /// Subscribes the caller to real-time download progress updates for a specific model.
    /// </summary>
    /// <param name="repoId">The model repository identifier.</param>
    Task SubscribeToModelDownload(string repoId);

    /// <summary>
    /// Unsubscribes the caller from real-time download progress updates for a specific model.
    /// </summary>
    /// <param name="repoId">The model repository identifier.</param>
    Task UnsubscribeFromModelDownload(string repoId);

    /// <summary>
    /// Generates semantic vector embeddings for the provided text. Auto-routes to an embedding model if necessary.
    /// </summary>
    /// <param name="repoId">The target model ID. If empty, the gateway resolves the active embedding model.</param>
    /// <param name="request">The embedding generation request parameters.</param>
    /// <returns>The generated vector and token count.</returns>
    Task<EmbeddingResponse> GenerateEmbeddingsAsync(string repoId, EmbeddingRequest request);

    /// <summary>
    /// Queries the embedding dimension (n_embd) of the specified model.
    /// </summary>
    /// <param name="repoId">The target model ID. If empty, the gateway resolves the active embedding model.</param>
    /// <returns>The size of the embedding vector.</returns>
    Task<int> GetEmbeddingDimensionAsync(string repoId);
}