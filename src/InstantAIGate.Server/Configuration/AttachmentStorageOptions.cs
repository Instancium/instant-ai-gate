namespace InstantAIGate.Server.Configuration;

using System;

/// <summary>
/// Configuration governing the strictly RAM-only Claim-Check attachment staging pool.
/// WHY RAM-ONLY BOUNDS: enforces hard per-item and aggregate memory ceilings alongside short TTLs
/// so binary uploads never touch disk (Incognito compatibility) and cannot exhaust server memory.
/// </summary>
public sealed class AttachmentStorageOptions
{
    /// <summary>
    /// Configuration section path in <c>appsettings.json</c>.
    /// </summary>
    public const string SectionName = "InstantAIGate:Attachments";

    /// <summary>
    /// Default maximum size of a single uploaded attachment (16 MiB).
    /// </summary>
    public const long DefaultMaxAttachmentBytes = 16L * 1024 * 1024;

    /// <summary>
    /// Default hard ceiling for total memory held by all staged attachments (128 MiB).
    /// </summary>
    public const long DefaultMaxTotalPoolBytes = 128L * 1024 * 1024;

    /// <summary>
    /// Gets or sets the maximum permitted byte length of a single uploaded attachment.
    /// </summary>
    public long MaxAttachmentBytes { get; set; } = DefaultMaxAttachmentBytes;

    /// <summary>
    /// Gets or sets the hard aggregate RAM ceiling across all staged attachments in the pool.
    /// </summary>
    public long MaxTotalPoolBytes { get; set; } = DefaultMaxTotalPoolBytes;

    /// <summary>
    /// Gets or sets the time-to-live in seconds before an unconsumed attachment is evicted from RAM.
    /// Defaults to 180 seconds (3 minutes).
    /// </summary>
    public int DefaultTtlSeconds { get; set; } = 180;

    /// <summary>
    /// Gets or sets the background sweep interval in seconds for purging expired attachments.
    /// Defaults to 30 seconds.
    /// </summary>
    public int CleanupIntervalSeconds { get; set; } = 30;

    /// <summary>
    /// Gets or sets a value indicating whether an attachment is removed immediately upon first read.
    /// Defaults to <c>true</c> so RAM is reclaimed as soon as inference resolves the reference.
    /// </summary>
    public bool ConsumeOnRead { get; set; } = true;

    /// <summary>
    /// Gets the configured TTL as a <see cref="TimeSpan"/>.
    /// </summary>
    public TimeSpan DefaultTtl => TimeSpan.FromSeconds(DefaultTtlSeconds);

    /// <summary>
    /// Gets the configured background cleanup cadence as a <see cref="TimeSpan"/>.
    /// </summary>
    public TimeSpan CleanupInterval => TimeSpan.FromSeconds(CleanupIntervalSeconds);

    /// <summary>
    /// Validates option bounds so misconfiguration fails fast at host startup.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when any limit or interval is out of range.</exception>
    public void Validate()
    {
        if (MaxAttachmentBytes < 1024)
        {
            throw new InvalidOperationException("AttachmentStorageOptions.MaxAttachmentBytes must be at least 1024 bytes.");
        }

        if (MaxTotalPoolBytes < MaxAttachmentBytes)
        {
            throw new InvalidOperationException(
                "AttachmentStorageOptions.MaxTotalPoolBytes must be greater than or equal to MaxAttachmentBytes.");
        }

        if (DefaultTtlSeconds < 5)
        {
            throw new InvalidOperationException("AttachmentStorageOptions.DefaultTtlSeconds must be at least 5 seconds.");
        }

        if (CleanupIntervalSeconds < 1)
        {
            throw new InvalidOperationException("AttachmentStorageOptions.CleanupIntervalSeconds must be at least 1 second.");
        }
    }
}