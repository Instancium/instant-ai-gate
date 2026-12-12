namespace InstantAIGate.Core.Services.Infrastructure;

using InstantAIGate.Core.Dtos.Infrastructure;
using InstantAIGate.Core.Interfaces.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;

/// <summary>
/// Aggregates results from multiple <see cref="IVramProbe"/> strategies and
/// returns the most informative snapshot. Platform-specific probes (DXGI/sysfs)
/// provide per-process and device-wide usage; the Vulkan probe provides an
/// authoritative total capacity that works on Linux+NVIDIA.
/// </summary>
/// <remarks>
/// Selection rules:
/// <list type="bullet">
///   <item>If any probe reports <c>IsGpuPresent == true</c>, the result is GPU-present.</item>
///   <item><c>TotalBytes</c> is the maximum across probes (Vulkan usually wins on Linux+NVIDIA).</item>
///   <item><c>UsedBytes</c> and <c>ProcessUsedBytes</c> are taken from the first probe that reports them non-zero
///       (DXGI/PDH on Windows, sysfs fdinfo on Linux), never overwritten by a zero-reporting probe.</item>
///   <item><c>ProviderName</c> is the name of the probe that supplied the total capacity.</item>
/// </list>
/// </remarks>
public sealed class CompositeVramProbe : IVramProbe
{
    private readonly IReadOnlyList<IVramProbe> _probes;
    private readonly ILogger<CompositeVramProbe> _logger;

    public CompositeVramProbe(IEnumerable<IVramProbe> probes, ILogger<CompositeVramProbe>? logger = null)
    {
        _probes = probes is IReadOnlyList<IVramProbe> list ? list : new List<IVramProbe>(probes);
        _logger = logger ?? NullLogger<CompositeVramProbe>.Instance;
    }

    public VramProbeResult Probe()
    {
        bool isGpuPresent = false;
        long totalBytes = 0;
        long usedBytes = 0;
        long processUsedBytes = 0;
        string providerName = VramProbeResult.FallbackProviderName;

        foreach (IVramProbe probe in _probes)
        {
            if (probe is null)
            {
                continue;
            }

            try
            {
                VramProbeResult current = probe.Probe();
                if (!current.IsGpuPresent)
                {
                    continue;
                }

                isGpuPresent = true;

                if (current.TotalBytes > totalBytes)
                {
                    totalBytes = current.TotalBytes;
                    providerName = current.ProviderName;
                }

                if (usedBytes == 0 && current.UsedBytes > 0)
                {
                    usedBytes = current.UsedBytes;
                }

                if (processUsedBytes == 0 && current.ProcessUsedBytes > 0)
                {
                    processUsedBytes = current.ProcessUsedBytes;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "VRAM probe {ProbeType} threw; skipping.", probe.GetType().Name);
            }
        }

        return isGpuPresent
            ? new VramProbeResult(totalBytes, usedBytes, processUsedBytes, providerName, true)
            : VramProbeResult.Unavailable;
    }
}