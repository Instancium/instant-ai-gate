namespace InstantAIGate.Core.Services.Infrastructure;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Dtos.Status;
using System;

/// <summary>
/// Pure, side-effect-free evaluator translating <see cref="HardwareMetricsDto"/> and
/// <see cref="ResourceGuardSettings"/> into Data Plane headroom warnings and pre-flight
/// vision VRAM estimates.
/// WHY PURE: keeps threshold math deterministic and unit-testable without native runtimes.
/// </summary>
public static class ResourceHeadroomEvaluator
{
    private const long BytesPerMegabyte = 1024L * 1024L;

    /// <summary>
    /// Evaluates live hardware metrics into a Data Plane <see cref="GatewayResourceHeadroom"/> snapshot.
    /// </summary>
    /// <param name="metrics">Captured host and GPU hardware metrics.</param>
    /// <param name="settings">Optional guard thresholds (defaults applied when omitted).</param>
    /// <param name="timestamp">Optional UTC timestamp override.</param>
    /// <returns>An immutable headroom snapshot with pressure classification and warning text.</returns>
    public static GatewayResourceHeadroom Evaluate(
        HardwareMetricsDto metrics,
        ResourceGuardSettings? settings = null,
        DateTimeOffset? timestamp = null)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        ResourceGuardSettings effective = settings ?? new ResourceGuardSettings();

        bool isGpuPresent = metrics.VramTotalBytes > 0;
        bool hasLiveUsage = isGpuPresent && metrics.VramUsedBytes > 0;
        long availableBytes = hasLiveUsage
            ? Math.Max(0L, metrics.VramTotalBytes - metrics.VramUsedBytes)
            : 0L;

        ResourcePressureLevel level = ResourcePressureLevel.Unknown;
        string? warning = null;

        if (hasLiveUsage)
        {
            long criticalFloor = Math.Max(0L, effective.CriticalFreeVramMb) * BytesPerMegabyte;
            long warningFloor = Math.Max(criticalFloor, effective.WarningFreeVramMb * BytesPerMegabyte);
            long freeMb = availableBytes / BytesPerMegabyte;
            long totalMb = metrics.VramTotalBytes / BytesPerMegabyte;

            if (availableBytes <= criticalFloor)
            {
                level = ResourcePressureLevel.Critical;
                warning = $"Critical VRAM pressure: {freeMb} MB free of {totalMb} MB. " +
                          "Large images or new contexts may fail; reduce image resolution, close idle sessions, or lower ContextSize.";
            }
            else if (availableBytes <= warningFloor)
            {
                level = ResourcePressureLevel.Warning;
                warning = $"Low VRAM headroom: {freeMb} MB free of {totalMb} MB. " +
                          "Prefer Compact/Balanced image presets or keep fewer concurrent contexts.";
            }
            else
            {
                level = ResourcePressureLevel.Normal;
            }
        }

        return new GatewayResourceHeadroom
        {
            Timestamp = timestamp ?? DateTimeOffset.UtcNow,
            IsGpuPresent = isGpuPresent,
            GpuProviderName = metrics.GpuProviderName,
            VramTotalBytes = metrics.VramTotalBytes,
            VramUsedBytes = metrics.VramUsedBytes,
            VramAvailableBytes = availableBytes,
            VramProcessUsedBytes = metrics.VramProcessUsedBytes,
            SystemTotalRamBytes = metrics.SystemTotalRamBytes,
            SystemAvailableRamBytes = metrics.SystemAvailableRamBytes,
            PressureLevel = level,
            WarningMessage = warning
        };
    }

    /// <summary>
    /// Estimates the minimum free GPU VRAM required to run a multimodal vision encoder pass
    /// (<c>mtmd_helper_eval_chunks</c>) safely without triggering a Vulkan/CUDA OOM crash.
    /// </summary>
    /// <param name="visionTokenCount">Exact vision token/position count produced by <c>mtmd_tokenize</c>.</param>
    /// <param name="settings">Optional guard thresholds.</param>
    /// <returns>Estimated required free VRAM in bytes.</returns>
    public static long EstimateRequiredVisionVramBytes(
        int visionTokenCount,
        ResourceGuardSettings? settings = null)
    {
        ResourceGuardSettings effective = settings ?? new ResourceGuardSettings();
        int safeTokens = Math.Max(0, visionTokenCount);
        double baseMb = Math.Max(0, effective.MinFreeVramMbForVision);
        double scaledMb = (safeTokens / 1000.0) * Math.Max(0, effective.VisionVramMbPer1000Tokens);
        return (long)Math.Ceiling((baseMb + scaledMb) * BytesPerMegabyte);
    }

    /// <summary>
    /// Formats a concise VRAM summary string suitable for operational error messages and logs.
    /// </summary>
    /// <param name="metrics">Captured hardware metrics, or <c>null</c> when unavailable.</param>
    /// <returns>Formatted diagnostic fragment.</returns>
    public static string FormatVramDiagnostic(HardwareMetricsDto? metrics)
    {
        if (metrics is null || metrics.VramTotalBytes <= 0)
        {
            return "VRAM telemetry unavailable";
        }

        long totalMb = metrics.VramTotalBytes / BytesPerMegabyte;
        if (metrics.VramUsedBytes <= 0)
        {
            return $"VRAM total {totalMb} MB ({metrics.GpuProviderName}; live usage unavailable)";
        }

        long usedMb = metrics.VramUsedBytes / BytesPerMegabyte;
        long freeMb = Math.Max(0L, metrics.VramTotalBytes - metrics.VramUsedBytes) / BytesPerMegabyte;
        return $"VRAM {usedMb}/{totalMb} MB used ({freeMb} MB free, {metrics.GpuProviderName})";
    }
}