namespace InstantAIGate.Client.Embeddings;

/// <summary>
/// Immutable progress snapshot of a bounded-parallel embedding batch, delivered through
/// <see cref="System.IProgress{T}"/> so consumers can map it onto any UI or logging surface
/// without the SDK depending on application-specific reporters.
/// </summary>
/// <param name="Completed">Number of chunks whose embedding has been produced.</param>
/// <param name="Total">Total number of chunks in the batch.</param>
public sealed record EmbeddingBatchProgress(int Completed, int Total);
