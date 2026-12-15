namespace InstantAIGate.Core.Dtos.Config;

using System;

/// <summary>
/// Configuration governing bounded RAM hibernation of inactive session KV-cache states.
/// WHY SEPARATE OPTIONS: keeps RAM spillover ceilings, per-snapshot safety bounds, and TTL
/// policies externalized without inflating <see cref="SessionSettings"/> or introducing
/// hardcoded memory limits in inference services.
/// </summary>
public sealed class KvCacheOffloadSettings
{
    /// <summary>
    /// Configuration section key inside server <c>appsettings.json</c>.
    /// </summary>
    public const string SectionName = "InstantAIGate:KvCacheOffload";

    /// <summary>
    /// Default hard aggregate RAM ceiling across all hibernated KV-cache snapshots (2 GiB).
    /// </summary>
    public const long DefaultMaxTotalPoolBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// Default hard per-snapshot ceiling (512 MiB) enforced before allocating managed state buffers.
    /// </summary>
    public const long DefaultMaxSnapshotBytes = 512L * 1024 * 1024;

    /// <summary>
    /// Default maximum number of hibernated session snapshots retained concurrently.
    /// </summary>
    public const int DefaultMaxSnapshots = 16;

    /// <summary>
    /// Default snapshot time-to-live in minutes before background or lazy eviction reclaims its RAM.
    /// </summary>
    public const int DefaultSnapshotTtlMinutes = 30;

    /// <summary>
    /// Gets or sets a value indicating whether inactive session KV-cache states are hibernated
    /// into bounded host RAM instead of being discarded when VRAM slots are reclaimed.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets the hard aggregate RAM ceiling in bytes across all stored KV-cache snapshots.
    /// </summary>
    public long MaxTotalPoolBytes { get; set; } = DefaultMaxTotalPoolBytes;

    /// <summary>
    /// Gets or sets the maximum permitted byte length of a single serialized KV-cache snapshot.
    /// Snapshots exceeding this threshold are skipped so one huge context cannot flush the pool
    /// or trigger excessive LOH pressure.
    /// </summary>
    public long MaxSnapshotBytes { get; set; } = DefaultMaxSnapshotBytes;

    /// <summary>
    /// Gets or sets the maximum number of distinct session snapshots kept in RAM simultaneously.
    /// </summary>
    public int MaxSnapshots { get; set; } = DefaultMaxSnapshots;

    /// <summary>
    /// Gets or sets the retention duration in minutes for an untouched hibernated snapshot.
    /// </summary>
    public int SnapshotTtlMinutes { get; set; } = DefaultSnapshotTtlMinutes;

    /// <summary>
    /// Gets the configured snapshot retention duration as a <see cref="TimeSpan"/>.
    /// </summary>
    public TimeSpan SnapshotTtl => TimeSpan.FromMinutes(SnapshotTtlMinutes);

    /// <summary>
    /// Validates option bounds so invalid memory ceilings fail fast at startup or store creation.
    /// </summary>
    public void Validate()
    {
        if (!Enabled)
        {
            return;
        }

        if (MaxTotalPoolBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxTotalPoolBytes),
                MaxTotalPoolBytes,
                "MaxTotalPoolBytes must be greater than zero when KV-cache offload is enabled.");
        }

        if (MaxSnapshotBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxSnapshotBytes),
                MaxSnapshotBytes,
                "MaxSnapshotBytes must be greater than zero when KV-cache offload is enabled.");
        }

        if (MaxSnapshotBytes > MaxTotalPoolBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxSnapshotBytes),
                MaxSnapshotBytes,
                $"MaxSnapshotBytes ({MaxSnapshotBytes}) cannot exceed MaxTotalPoolBytes ({MaxTotalPoolBytes}).");
        }

        if (MaxSnapshots <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxSnapshots),
                MaxSnapshots,
                "MaxSnapshots must be greater than zero when KV-cache offload is enabled.");
        }

        if (SnapshotTtlMinutes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(SnapshotTtlMinutes),
                SnapshotTtlMinutes,
                "SnapshotTtlMinutes must be greater than zero when KV-cache offload is enabled.");
        }
    }
}