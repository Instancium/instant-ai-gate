namespace InstantAIGate.Core.Dtos.Status;

using System;

/// <summary>
/// Coarse-grained memory pressure classification reported on the Data Plane so clients can
/// warn operators or adjust their own client-side context budget before hitting GPU OOM.
/// </summary>
public enum ResourcePressureLevel
{
    /// <summary>Live GPU VRAM usage could not be measured on the current host.</summary>
    Unknown = 0,

    /// <summary>Ample VRAM headroom is available for contexts and multimodal vision passes.</summary>
    Normal = 1,

    /// <summary>Free VRAM is below the configured warning threshold; large images or extra contexts may fail.</summary>
    Warning = 2,

    /// <summary>Free VRAM is critically low; native allocations or vision evaluations are likely to be rejected.</summary>
    Critical = 3
}

/// <summary>
/// Read-only Data Plane hardware headroom snapshot allowing clients without Admin credentials
/// to observe live VRAM and RAM pressure while owning all context management decisions.
/// </summary>
public sealed record GatewayResourceHeadroom
{
    /// <summary>UTC timestamp when the snapshot was captured.</summary>
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Whether a discrete or Vulkan-visible GPU is present.</summary>
    public bool IsGpuPresent { get; init; }

    /// <summary>Human-readable telemetry provider identifier.</summary>
    public string GpuProviderName { get; init; } = "Unknown";

    /// <summary>Total dedicated GPU VRAM in bytes (0 when unavailable).</summary>
    public long VramTotalBytes { get; init; }

    /// <summary>Currently occupied GPU VRAM in bytes (0 when usage cannot be measured).</summary>
    public long VramUsedBytes { get; init; }

    /// <summary>Estimated free GPU VRAM in bytes (0 when usage cannot be measured).</summary>
    public long VramAvailableBytes { get; init; }

    /// <summary>GPU VRAM attributed to the gateway process in bytes.</summary>
    public long VramProcessUsedBytes { get; init; }

    /// <summary>Total host system RAM in bytes.</summary>
    public long SystemTotalRamBytes { get; init; }

    /// <summary>Available host system RAM in bytes.</summary>
    public long SystemAvailableRamBytes { get; init; }

    /// <summary>Evaluated VRAM pressure level.</summary>
    public ResourcePressureLevel PressureLevel { get; init; } = ResourcePressureLevel.Unknown;

    /// <summary>Optional actionable warning message when <see cref="PressureLevel"/> is Warning or Critical.</summary>
    public string? WarningMessage { get; init; }
}