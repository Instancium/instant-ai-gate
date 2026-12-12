namespace InstantAIGate.Core.Dtos.Session;

/// <summary>
/// Deterministic machine-readable classification for operational failures pushed over the
/// gateway SignalR Data Plane.
/// WHY: bare error strings forced clients to rely on brittle substring heuristics for retry
/// and recovery decisions (ADR-0001 G2). A stable enum contract decouples SDK and CLI error
/// classification from human-readable diagnostic phrasing.
/// </summary>
public enum GatewayErrorCode
{
    /// <summary>
    /// Unclassified or unexpected operational failure.
    /// </summary>
    Unknown = 0,

    /// <summary>
    /// Gateway is still downloading, loading, or faulted during startup and cannot serve sessions yet.
    /// </summary>
    ModelNotReady = 1,

    /// <summary>
    /// Requested model is not currently loaded in the gateway VRAM pool, or no active model exists.
    /// </summary>
    ModelNotLoaded = 2,

    /// <summary>
    /// Target session identifier does not exist or has already been evicted.
    /// </summary>
    SessionNotFound = 3,

    /// <summary>
    /// Operation exceeds the model context window capacity.
    /// </summary>
    ContextOverflow = 4,

    /// <summary>
    /// Gateway request queue has reached its configured concurrency ceiling.
    /// </summary>
    QueueFull = 5,

    /// <summary>
    /// Requested operation is unsupported under the active hardware or model configuration
    /// (for example, physical KV-cache shift with FlashAttention or GPU offload).
    /// </summary>
    UnsupportedOperation = 6,

    /// <summary>
    /// Caller supplied an out-of-range or invalid argument (for example, invalid rollback offset).
    /// </summary>
    InvalidArgument = 7,

    /// <summary>
    /// Native inference execution failed during prefill, decoding, or token generation.
    /// </summary>
    InferenceFailed = 8,

    /// <summary>
    /// Session lifecycle or KV-cache state mutation failed outside the more specific categories.
    /// </summary>
    SessionMutationFailed = 9,

    /// <summary>
    /// Referenced Claim-Check attachment identifier does not exist, was already consumed,
    /// or exceeded its RAM-only TTL before inference started.
    /// </summary>
    AttachmentNotFound = 10,

    /// <summary>
    /// Available GPU VRAM is insufficient to allocate a native context or execute a multimodal
    /// vision evaluation safely. The server refuses the operation without mutating client context.
    /// </summary>
    InsufficientVram = 11
}