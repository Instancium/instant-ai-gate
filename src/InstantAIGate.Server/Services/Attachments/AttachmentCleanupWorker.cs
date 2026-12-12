namespace InstantAIGate.Server.Services.Attachments;

using System;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Server.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// Background worker periodically sweeping expired Claim-Check attachments from RAM
/// so abandoned uploads never linger beyond their configured TTL.
/// </summary>
public sealed class AttachmentCleanupWorker : BackgroundService
{
    private readonly IAttachmentStore _store;
    private readonly AttachmentStorageOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AttachmentCleanupWorker> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AttachmentCleanupWorker"/> class.
    /// </summary>
    /// <param name="store">The RAM-only attachment store to sweep.</param>
    /// <param name="options">Validated attachment storage options supplying cleanup cadence.</param>
    /// <param name="logger">Diagnostics logger.</param>
    /// <param name="timeProvider">Optional clock abstraction for deterministic scheduling.</param>
    public AttachmentCleanupWorker(
        IAttachmentStore store,
        IOptions<AttachmentStorageOptions> options,
        ILogger<AttachmentCleanupWorker> logger,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_options.CleanupInterval, _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                int purged = _store.PurgeExpired();
                if (purged > 0)
                {
                    _logger.LogDebug(
                        "Purged {PurgedCount} expired RAM attachment(s). Remaining pool bytes: {PoolBytes}.",
                        purged,
                        _store.CurrentTotalBytes);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown.
        }
    }
}