namespace InstantAIGate.Client.Context;

/// <summary>
/// Identifies the physical KV-cache mutation a surgery operation applied.
/// WHY EXPOSED: the same logical Trim resolves to different native primitives depending on the
/// model's hardware profile, and callers auditing context integrity need to know which one ran.
/// </summary>
public enum ContextSurgeryMechanism
{
    /// <summary>
    /// Sliding-window eviction (ShiftSessionCache). Valid only on CPU / plain KV-cache profiles;
    /// FlashAttention or GPU offload rejects it at the native guard.
    /// </summary>
    Shift = 0,

    /// <summary>
    /// Rollback to the pinned prefix followed by re-decoding the retained suffix. The deterministic
    /// fallback used when physical shifting is unsupported (FlashAttention / GPU offload).
    /// </summary>
    RollbackRedecode = 1,

    /// <summary>
    /// Full session destruction (DestroySession), resetting the cached token count to zero.
    /// </summary>
    Destroy = 2
}
