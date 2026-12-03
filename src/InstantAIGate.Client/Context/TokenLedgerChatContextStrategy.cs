namespace InstantAIGate.Client.Context;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Core.Dtos.Inference;

/// <summary>
/// KV-cache strategy that retains the session across turns and maintains a verified per-turn token
/// ledger, enabling context surgery without any server-side turn metadata.
/// <para>
/// LEDGER CONTRACT: the first sealed turn is treated as the shared system prefix and its end is
/// exposed through <see cref="PrefixEndPos"/>; every later turn appends a
/// <see cref="SessionTurnTokenSpan"/> whose start equals the previous verified end. Each seal reads
/// GetSessionTokenCount once (one additional RPC per turn) and rejects any shortfall against the
/// ledger baseline, because a decrease can only mean eviction or an external mutation.
/// </para>
/// <para>
/// TURN CONTENT: the strategy retains both sides of every turn through
/// <see cref="IChatTurnObserver"/> — the submitted message and the assistant response. WHY:
/// compaction distills the conversation, and the Data Plane returns neither turn text nor turn
/// boundaries. Entries are nullable because a custom chat client may not notify the observer, or
/// a turn may fail before producing a response; surgery must then refuse to distill.
/// </para>
/// <para>
/// INTEGRITY: reconnect detection and post-reconnect verification are delegated to
/// <see cref="SessionReconnectGuard"/>; a failed verification latches the strategy so a polluted
/// cache can never be reused silently. The verification baseline is nullable on purpose: before the
/// first seal there is nothing to verify, and passing a zero baseline would make the guard issue a
/// pointless verification read on the very first join.
/// </para>
/// <para>
/// TESTABILITY: lifecycle RPCs flow through the internal <see cref="IGatewaySessionCommands"/> seam;
/// the internal constructor accepts a factory so unit tests can substitute a deterministic fake.
/// Not thread-safe: owned by a single chat client that serializes turns.
/// </para>
/// </summary>
public sealed class TokenLedgerChatContextStrategy : IChatContextStrategy, IChatTurnObserver
{
    private readonly SessionReconnectGuard _guard = new();
    private readonly Func<IChatSessionScope, IGatewaySessionCommands> _commandsFactory;
    private readonly List<SessionTurnTokenSpan> _turnSpans = [];
    private readonly List<ChatMessage?> _turnMessages = [];
    private readonly List<string?> _turnResponses = [];
    private ChatMessage? _pendingTurnMessage;
    private string? _pendingTurnResponse;
    private int _pastTokens;
    private int _nextTurnIndex;
    private int? _turnStartPos;
    private int? _prefixEndPos;

    /// <summary>
    /// Initializes a new instance of the <see cref="TokenLedgerChatContextStrategy"/> class
    /// bound to the live SignalR hub transport.
    /// </summary>
    public TokenLedgerChatContextStrategy()
        : this(null)
    {
    }

    /// <summary>
    /// Initializes a new instance with an explicit session-commands factory (test seam).
    /// WHY internal: the seam type is internal by design and must not leak into the public API surface.
    /// </summary>
    /// <param name="commandsFactory">
    /// Factory resolving the commands adapter from the active scope, or <c>null</c> for the default hub adapter.
    /// </param>
    internal TokenLedgerChatContextStrategy(Func<IChatSessionScope, IGatewaySessionCommands>? commandsFactory)
    {
        _commandsFactory = commandsFactory ?? HubGatewaySessionCommands.FromScope;
    }

    /// <summary>
    /// Gets a read-only view of the recorded turn spans for the current ledger generation.
    /// </summary>
    public IReadOnlyList<SessionTurnTokenSpan> TurnSpans => _turnSpans.AsReadOnly();

    /// <summary>
    /// Gets the last verified cached token count for the session.
    /// </summary>
    public int PastTokens => _pastTokens;

    /// <summary>
    /// Gets the end position of the first sealed turn (the shared system prefix), or <c>null</c>
    /// before the first turn is sealed or after a full reset.
    /// WHY SEPARATE FROM SPANS: surgery removes conversation turns but must preserve the prefix,
    /// so the prefix boundary has to survive turn-ledger invalidation.
    /// </summary>
    public int? PrefixEndPos => _prefixEndPos;

    /// <summary>
    /// Gets the message recorded for each ledger turn, positionally aligned with <see cref="TurnSpans"/>.
    /// </summary>
    internal IReadOnlyList<ChatMessage?> TurnMessages => _turnMessages.AsReadOnly();

    /// <summary>
    /// Gets the assistant response recorded for each ledger turn, positionally aligned with
    /// <see cref="TurnSpans"/>. A null entry means the transcript is incomplete.
    /// </summary>
    internal IReadOnlyList<string?> TurnResponses => _turnResponses.AsReadOnly();

    /// <inheritdoc />
    public async Task PrepareTurnAsync(IChatSessionScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        IGatewaySessionCommands commands = _commandsFactory(scope);

        // WHY NULLABLE: a zero baseline is not a verification target. Passing 0 would make the
        // guard read the token count on the first join, adding an RPC that verifies nothing.
        int? verificationBaseline = _pastTokens > 0 ? _pastTokens : null;
        await _guard.EnsureJoinedAsync(
            commands,
            scope.SessionId,
            scope.RepoId,
            verificationBaseline,
            cancellationToken).ConfigureAwait(false);

        _turnStartPos = _pastTokens;
    }

    /// <inheritdoc />
    public async Task SealTurnAsync(IChatSessionScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!_guard.IsJoined || _guard.IsFaulted || _turnStartPos is not int start)
        {
            return;
        }

        IGatewaySessionCommands commands = _commandsFactory(scope);
        int actual = await commands.GetTokenCountAsync(scope.SessionId, cancellationToken).ConfigureAwait(false);

        // WHY strict: ledger turns only append tokens. Any decrease means the session was evicted
        // or mutated outside this client, so the recorded spans can no longer be trusted.
        if (actual < start)
        {
            _guard.Fault();
            throw new GatewaySessionLostException(
                scope.SessionId,
                $"the server retains {actual} tokens, which is below the ledger turn start {start}. " +
                "The session was evicted or its KV-cache was mutated outside this client.");
        }

        _turnSpans.Add(new SessionTurnTokenSpan(_nextTurnIndex++, start, actual));
        _turnMessages.Add(_pendingTurnMessage);
        _turnResponses.Add(_pendingTurnResponse);
        _pendingTurnMessage = null;
        _pendingTurnResponse = null;
        _prefixEndPos ??= actual;
        _pastTokens = actual;
        _turnStartPos = null;
    }

    /// <inheritdoc />
    public async Task CloseAsync(IChatSessionScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!_guard.IsJoined)
        {
            return;
        }

        try
        {
            IGatewaySessionCommands commands = _commandsFactory(scope);
            await commands.LeaveAsync(scope.SessionId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            InvalidateAll(0);
        }
    }

    /// <summary>
    /// Explicit implementation so the public strategy surface stays unchanged while the chat client
    /// can still hand over turn content.
    /// </summary>
    void IChatTurnObserver.OnTurnStarting(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        _pendingTurnMessage = message;
    }

    /// <summary>
    /// Explicit implementation capturing the assistant side of the turn before it is sealed.
    /// </summary>
    void IChatTurnObserver.OnTurnCompleted(string assistantText)
    {
        ArgumentNullException.ThrowIfNull(assistantText);
        _pendingTurnResponse = assistantText;
    }

    /// <summary>
    /// Drops recorded turn spans and their transcript after a mutation that preserved the system
    /// prefix, re-baselining the ledger to a caller-verified token count.
    /// </summary>
    /// <param name="verifiedPastTokens">Token count read from the gateway after the mutation.</param>
    internal void InvalidateTurns(int verifiedPastTokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(verifiedPastTokens);
        _turnSpans.Clear();
        _turnMessages.Clear();
        _turnResponses.Clear();
        _pendingTurnMessage = null;
        _pendingTurnResponse = null;
        _nextTurnIndex = 0;
        _pastTokens = verifiedPastTokens;
        _turnStartPos = null;
    }

    /// <summary>
    /// Drops the transcript, the prefix boundary, and the session binding after a mutation that
    /// destroyed the session content.
    /// WHY THE BINDING IS RESET: the gateway no longer knows the session, so the next turn must
    /// perform an explicit join instead of reusing the remembered connection identity.
    /// </summary>
    /// <param name="verifiedPastTokens">Token count read from the gateway after the mutation.</param>
    internal void InvalidateAll(int verifiedPastTokens)
    {
        InvalidateTurns(verifiedPastTokens);
        _prefixEndPos = null;
        _guard.Reset();
    }

    /// <summary>
    /// Replaces the ledger with retained spans whose positions were rebased after a physical shift,
    /// preserving their transcript.
    /// WHY NOT INVALIDATE: dropping retained spans would blind every subsequent surgery call, so a
    /// second trim could no longer address the turns that survived the first one.
    /// </summary>
    /// <param name="verifiedPastTokens">Token count read from the gateway after the mutation.</param>
    /// <param name="spans">Retained spans with rebased positions and contiguous ordinals.</param>
    /// <param name="messages">Messages positionally aligned with <paramref name="spans"/>.</param>
    /// <param name="responses">Responses positionally aligned with <paramref name="spans"/>.</param>
    internal void RebaselineTurns(
        int verifiedPastTokens,
        IReadOnlyList<SessionTurnTokenSpan> spans,
        IReadOnlyList<ChatMessage?> messages,
        IReadOnlyList<string?> responses)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(verifiedPastTokens);
        ArgumentNullException.ThrowIfNull(spans);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(responses);
        if (spans.Count != messages.Count || spans.Count != responses.Count)
        {
            throw new ArgumentException(
                "Spans, messages and responses must be positionally aligned.", nameof(spans));
        }

        _turnSpans.Clear();
        _turnSpans.AddRange(spans);
        _turnMessages.Clear();
        _turnMessages.AddRange(messages);
        _turnResponses.Clear();
        _turnResponses.AddRange(responses);
        _pendingTurnMessage = null;
        _pendingTurnResponse = null;
        _nextTurnIndex = spans.Count;
        _pastTokens = verifiedPastTokens;
        _turnStartPos = null;
    }
}
