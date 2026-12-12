namespace InstantAIGate.Core.Dtos.Config;

/// <summary>
/// Configurable thresholds governing read-only VRAM headroom warnings and pre-flight OOM/abort guards.
/// WHY OPTIONS: avoids hardcoded ceilings in core/native services so operators can tune headroom
/// floors per GPU class while preserving strict Zero-Mutation on client context.
/// </summary>
public sealed class ResourceGuardSettings
{
    /// <summary>
    /// Configuration section key inside server <c>appsettings.json</c>.
    /// </summary>
    public const string SectionName = "InstantAIGate:ResourceGuard";

    /// <summary>
    /// Gets or sets a value indicating whether native multimodal vision evaluations are checked
    /// against safe vision-token limits and live VRAM headroom before entering unmanaged C++ code.
    /// Defaults to <c>true</c>.
    /// </summary>
    public bool EnableVramPreFlightGuard { get; set; } = true;

    /// <summary>
    /// Gets or sets the maximum number of post-merge vision tokens allowed for a single image
    /// before rejecting the turn pre-flight.
    /// WHY HARD CEILING: ultra-wide or 4K uncompressed images (for example 4096x1024 -> 4096+ vision tokens)
    /// can exceed Vulkan <c>maxStorageBufferRange</c> or ggml graph limits inside <c>mtmd</c>, triggering
    /// an uncatchable native <c>GGML_ABORT</c> (<c>0xc0000409</c>) even when total VRAM appears sufficient.
    /// Set to <c>0</c> to disable the per-image token ceiling. Defaults to 2560 tokens.
    /// </summary>
    public int MaxVisionTokensPerImage { get; set; } = 2560;

    /// <summary>
    /// Gets or sets the free VRAM threshold in megabytes below which telemetry reports
    /// <c>Warning</c> pressure. Defaults to 1024 MB.
    /// </summary>
    public int WarningFreeVramMb { get; set; } = 1024;

    /// <summary>
    /// Gets or sets the free VRAM threshold in megabytes below which telemetry reports
    /// <c>Critical</c> pressure. Defaults to 512 MB.
    /// </summary>
    public int CriticalFreeVramMb { get; set; } = 512;

    /// <summary>
    /// Gets or sets the baseline free VRAM floor in megabytes required before dispatching
    /// a GPU multimodal vision encoding pass (<c>mtmd_helper_eval_chunks</c>). Defaults to 384 MB.
    /// </summary>
    public int MinFreeVramMbForVision { get; set; } = 384;

    /// <summary>
    /// Gets or sets the estimated additional scratchpad VRAM in megabytes per 1,000 vision tokens
    /// during multimodal encoder evaluation. Defaults to 256 MB.
    /// </summary>
    public int VisionVramMbPer1000Tokens { get; set; } = 256;
}