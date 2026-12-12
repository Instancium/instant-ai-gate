namespace InstantAIGate.Client.Context;

using System;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Chat;
using InstantAIGate.Core.Dtos.Inference;

/// <summary>
/// Guarantees that a configured system prefix is evaluated as turn 0 before any user prompt
/// enters a <see cref="TokenLedgerChatContextStrategy"/> session.
/// WHY: <see cref="TokenLedgerChatContextStrategy"/> pins the end of the first sealed turn as
/// <see cref="TokenLedgerChatContextStrategy.PrefixEndPos"/>. Without an explicit turn-0 warmup,
/// the first user question becomes the immutable prefix and cannot be trimmed later. Checking
/// <see cref="TokenLedgerChatContextStrategy.PrefixEndPos"/> also automatically re-warms after <c>NukeAsync</c>.
/// </summary>
public sealed class PrefixWarmedSessionGuard : IDisposable
{
    private readonly IChatClient _client;
    private readonly Func<bool> _isPrefixPinned;
    private readonly ChatMessage? _systemPrefix;
    private readonly SemaphoreSlim _warmupLock = new(1, 1);

    /// <summary>
    /// Initializes a new instance bound directly to a <see cref="TokenLedgerChatContextStrategy"/>.
    /// </summary>
    /// <param name="client">The chat client owning the session.</param>
    /// <param name="ledger">The token ledger strategy tracking <c>PrefixEndPos</c>.</param>
    /// <param name="systemPrefix">Optional system prefix message to pin as turn 0.</param>
    public PrefixWarmedSessionGuard(
        IChatClient client,
        TokenLedgerChatContextStrategy ledger,
        ChatMessage? systemPrefix)
        : this(client, () => ledger.PrefixEndPos is not null, systemPrefix)
    {
        ArgumentNullException.ThrowIfNull(ledger);
    }

    /// <summary>
    /// Initializes a new instance with an explicit pin-state predicate (enables deterministic unit testing).
    /// </summary>
    /// <param name="client">The chat client owning the session.</param>
    /// <param name="isPrefixPinned">Predicate returning <c>true</c> when turn 0 is already pinned.</param>
    /// <param name="systemPrefix">Optional system prefix message to pin as turn 0.</param>
    public PrefixWarmedSessionGuard(
        IChatClient client,
        Func<bool> isPrefixPinned,
        ChatMessage? systemPrefix)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(isPrefixPinned);
        _client = client;
        _isPrefixPinned = isPrefixPinned;
        _systemPrefix = systemPrefix;
    }

    /// <summary>
    /// Ensures the configured system prefix has been evaluated and pinned into KV-cache.
    /// Performs no RPC when no prefix was configured or the prefix is already pinned.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel prefix warmup.</param>
    /// <returns><c>true</c> if a warmup turn was executed; <c>false</c> if already pinned or skipped.</returns>
    public async Task<bool> EnsurePrefixWarmedAsync(CancellationToken cancellationToken = default)
    {
        if (_systemPrefix is null || _isPrefixPinned())
        {
            return false;
        }

        await _warmupLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isPrefixPinned())
            {
                return false;
            }

            await _client.CompleteAsync(_systemPrefix, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _warmupLock.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _warmupLock.Dispose();
    }
}