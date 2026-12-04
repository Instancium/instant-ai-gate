namespace InstantAIGate.Client.Context;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Chat;
using InstantAIGate.Client.Telemetry;
using InstantAIGate.Client.Transport;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Status;
using Microsoft.AspNetCore.SignalR.Client;

/// <summary>
/// Default <see cref="IChatContextSurgery"/> implementation mutating a retained session's KV-cache
/// through the Data Plane primitives, with every mutation verified by reading the cached token
/// count back from the gateway.
/// <para>
/// HARDWARE-AWARE TRIMMING (ADR-0001 G3): on CPU / plain KV-cache profiles <see cref="TrimAsync"/>
/// uses physical shifting (<c>ShiftSessionCache</c>). Under FlashAttention or GPU offload, where
/// native shifting is unsupported, the client orchestrates a deterministic rollback-and-re-decode
/// pipeline (<c>RollbackSession</c> to the pinned prefix followed by per-turn
/// <c>DecodeSessionMessages</c> prefill) without server-side history mutations or regenerated
/// assistant content.
/// </para>
/// <para>
/// CONCURRENCY (ADR-0001 G2): session-addressed error envelopes remove the need for connection-wide
/// turn serialization; callers remain responsible for not overlapping surgery and chat turns on the
/// same session instance.
/// </para>
/// </summary>
public sealed class GatewayChatContextSurgery : IChatContextSurgery
{
    private readonly IChatClient _client;
    private readonly TokenLedgerChatContextStrategy _ledger;
    private readonly IGatewayConnection _connection;
    private readonly IGatewayTelemetryClient _telemetry;
    private readonly IChatMapReduceClient? _mapReduce;
    private readonly ChatContextSurgeryOptions? _options;
    private readonly Func<IChatSessionScope, IGatewaySessionCommands> _commandsFactory;

    /// <summary>
    /// Initializes a surgery component supporting <c>Trim</c> and <c>Nuke</c> only.
    /// WHY A SEPARATE OVERLOAD: consumers that never compact must not be forced to supply a
    /// distillation pipeline and domain prompt factories.
    /// </summary>
    /// <param name="client">The chat client owning the session.</param>
    /// <param name="ledger">The ledger strategy the client was created with.</param>
    /// <param name="connection">The shared gateway connection.</param>
    /// <param name="telemetry">Data Plane telemetry used for hardware-aware mechanism selection.</param>
    public GatewayChatContextSurgery(
        IChatClient client,
        TokenLedgerChatContextStrategy ledger,
        IGatewayConnection connection,
        IGatewayTelemetryClient telemetry)
        : this(client, ledger, connection, telemetry, null, null)
    {
    }

    /// <summary>
    /// Initializes a surgery component with the distillation pipeline required by <c>Compact</c>.
    /// </summary>
    /// <param name="client">The chat client owning the session.</param>
    /// <param name="ledger">The ledger strategy the client was created with.</param>
    /// <param name="connection">The shared gateway connection.</param>
    /// <param name="telemetry">Data Plane telemetry used for hardware-aware mechanism selection.</param>
    /// <param name="mapReduce">The checkpointed Map-Reduce pipeline used for distillation.</param>
    /// <param name="options">Caller-supplied prefix and prompt factories.</param>
    public GatewayChatContextSurgery(
        IChatClient client,
        TokenLedgerChatContextStrategy ledger,
        IGatewayConnection connection,
        IGatewayTelemetryClient telemetry,
        IChatMapReduceClient? mapReduce,
        ChatContextSurgeryOptions? options)
        : this(client, ledger, connection, telemetry, mapReduce, options, null)
    {
    }

    /// <summary>
    /// Initializes a new instance with an explicit session-commands factory (test seam).
    /// </summary>
    internal GatewayChatContextSurgery(
        IChatClient client,
        TokenLedgerChatContextStrategy ledger,
        IGatewayConnection connection,
        IGatewayTelemetryClient telemetry,
        IChatMapReduceClient? mapReduce,
        ChatContextSurgeryOptions? options,
        Func<IChatSessionScope, IGatewaySessionCommands>? commandsFactory)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(telemetry);
        if ((mapReduce is null) != (options is null))
        {
            throw new ArgumentException(
                "The distillation pipeline and its options must be supplied together.", nameof(options));
        }

        options?.Validate();
        _client = client;
        _ledger = ledger;
        _connection = connection;
        _telemetry = telemetry;
        _mapReduce = mapReduce;
        _options = options;
        _commandsFactory = commandsFactory ?? HubGatewaySessionCommands.FromScope;
    }

    /// <inheritdoc />
    public async Task<ContextSurgeryResult> TrimAsync(int keepRecentTurns, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(keepRecentTurns);
        IGatewaySessionCommands commands = await ResolveCommandsAsync(cancellationToken).ConfigureAwait(false);

        int before = await commands.GetTokenCountAsync(_client.SessionId, cancellationToken).ConfigureAwait(false);
        EnsureLedgerMatchesServer(before);

        if (_ledger.PrefixEndPos is not int prefixEnd)
        {
            return new ContextSurgeryResult(before, before, 0, ContextSurgeryMechanism.Shift);
        }

        IReadOnlyList<SessionTurnTokenSpan> spans = _ledger.TurnSpans;
        int firstConversation = IsPrefixSpan(spans, prefixEnd) ? 1 : 0;
        int conversationCount = spans.Count - firstConversation;
        if (conversationCount <= keepRecentTurns)
        {
            return new ContextSurgeryResult(before, before, 0, ContextSurgeryMechanism.Shift);
        }

        int retainedStart = spans.Count - keepRecentTurns;
        NativeModelDetails details = await ResolveModelDetailsAsync(cancellationToken).ConfigureAwait(false);
        if (details.FlashAttention || details.GpuLayers > 0)
        {
            return await TrimByRollbackRedecodeAsync(
                commands,
                spans,
                prefixEnd,
                firstConversation,
                retainedStart,
                before,
                cancellationToken).ConfigureAwait(false);
        }

        return await TrimByShiftAsync(
            commands,
            spans,
            prefixEnd,
            firstConversation,
            retainedStart,
            keepRecentTurns,
            before,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ContextSurgeryResult> CompactAsync(CancellationToken cancellationToken = default)
    {
        if (_mapReduce is null || _options is null)
        {
            throw new InvalidOperationException(
                "Compaction requires the distillation pipeline. Construct GatewayChatContextSurgery " +
                "with an IChatMapReduceClient and ChatContextSurgeryOptions.");
        }

        IGatewaySessionCommands commands = await ResolveCommandsAsync(cancellationToken).ConfigureAwait(false);
        int before = await commands.GetTokenCountAsync(_client.SessionId, cancellationToken).ConfigureAwait(false);
        EnsureLedgerMatchesServer(before);
        List<ChatMessage> mapMessages = BuildDistillationMessages();

        if (mapMessages.Count == 0)
        {
            return new ContextSurgeryResult(before, before, 0, ContextSurgeryMechanism.Destroy);
        }

        string summary = await _mapReduce.CompleteAsync(
            new ChatMapReduceRequest
            {
                WarmupMessage = _options.PrefixMessage,
                MapMessages = mapMessages,
                FinalPromptFactory = _options.FinalPromptFactory,
                MaxAggregatedChars = _options.MaxAggregatedChars,
                ReduceGroupSize = _options.ReduceGroupSize,
                MaxTurnAttempts = _options.MaxTurnAttempts,
                Progress = _options.Progress
            },
            cancellationToken).ConfigureAwait(false);

        await commands.DestroyAsync(_client.SessionId, cancellationToken).ConfigureAwait(false);
        int destroyed = await commands.GetTokenCountAsync(_client.SessionId, cancellationToken).ConfigureAwait(false);
        if (destroyed != 0)
        {
            throw new GatewaySessionLostException(
                _client.SessionId,
                $"compaction verification failed: expected an empty cache after destruction, " +
                $"but the gateway reports {destroyed} tokens.");
        }

        _ledger.InvalidateAll(0);

        await _client.CompleteAsync(_options.PrefixMessage, cancellationToken).ConfigureAwait(false);
        await _client.CompleteAsync(new ChatMessage("user", summary), cancellationToken).ConfigureAwait(false);
        return new ContextSurgeryResult(
            before, _ledger.PastTokens, mapMessages.Count, ContextSurgeryMechanism.Destroy);
    }

    /// <inheritdoc />
    public async Task<ContextSurgeryResult> NukeAsync(CancellationToken cancellationToken = default)
    {
        IGatewaySessionCommands commands = await ResolveCommandsAsync(cancellationToken).ConfigureAwait(false);
        int before = await commands.GetTokenCountAsync(_client.SessionId, cancellationToken).ConfigureAwait(false);
        EnsureLedgerMatchesServer(before);
        int turnsRemoved = ConversationTurnCount();

        await commands.DestroyAsync(_client.SessionId, cancellationToken).ConfigureAwait(false);
        int after = await commands.GetTokenCountAsync(_client.SessionId, cancellationToken).ConfigureAwait(false);
        if (after != 0)
        {
            throw new GatewaySessionLostException(
                _client.SessionId,
                $"nuke verification failed: expected an empty cache, but the gateway reports {after} tokens.");
        }

        _ledger.InvalidateAll(0);
        return new ContextSurgeryResult(before, 0, turnsRemoved, ContextSurgeryMechanism.Destroy);
    }

    private async Task<ContextSurgeryResult> TrimByShiftAsync(
        IGatewaySessionCommands commands,
        IReadOnlyList<SessionTurnTokenSpan> spans,
        int prefixEnd,
        int firstConversation,
        int retainedStart,
        int keepRecentTurns,
        int before,
        CancellationToken cancellationToken)
    {
        int removeStart = spans[firstConversation].StartPos;
        int removeEnd = keepRecentTurns == 0 ? before : spans[retainedStart].StartPos;
        int removeCount = removeEnd - removeStart;
        if (removeStart != prefixEnd)
        {
            throw new GatewaySessionLostException(
                _client.SessionId,
                $"the ledger is not contiguous: the first conversation turn starts at {removeStart} " +
                $"while the system prefix ends at {prefixEnd}.");
        }

        if (removeCount <= 0)
        {
            return new ContextSurgeryResult(before, before, 0, ContextSurgeryMechanism.Shift);
        }

        await commands.ShiftAsync(_client.SessionId, removeStart, removeCount, cancellationToken).ConfigureAwait(false);
        int after = await commands.GetTokenCountAsync(_client.SessionId, cancellationToken).ConfigureAwait(false);
        if (after != before - removeCount)
        {
            throw new GatewaySessionLostException(
                _client.SessionId,
                $"shift verification failed: expected {before - removeCount} cached tokens after removing " +
                $"{removeCount}, but the gateway reports {after}.");
        }

        RebaselineRetainedTurns(spans, retainedStart, removeCount, after);
        return new ContextSurgeryResult(
            before, after, retainedStart - firstConversation, ContextSurgeryMechanism.Shift);
    }

    private async Task<ContextSurgeryResult> TrimByRollbackRedecodeAsync(
        IGatewaySessionCommands commands,
        IReadOnlyList<SessionTurnTokenSpan> spans,
        int prefixEnd,
        int firstConversation,
        int retainedStart,
        int before,
        CancellationToken cancellationToken)
    {
        var retainedTurns = new List<(ChatMessage UserMessage, string AssistantResponse)>(spans.Count - retainedStart);
        for (int i = retainedStart; i < spans.Count; i++)
        {
            ChatMessage? message = _ledger.TurnMessages[i];
            string? response = _ledger.TurnResponses[i];
            if (message is null || response is null)
            {
                throw new InvalidOperationException(
                    $"The transcript of turn {spans[i].TurnIndex} is incomplete, so rollback-and-re-decode " +
                    "cannot preserve retained context. Only turns captured through the ledger observer " +
                    "can be re-decoded.");
            }

            retainedTurns.Add((message, response));
        }

        await commands.RollbackAsync(_client.SessionId, prefixEnd, cancellationToken).ConfigureAwait(false);
        int cursor = await commands.GetTokenCountAsync(_client.SessionId, cancellationToken).ConfigureAwait(false);
        if (cursor != prefixEnd)
        {
            throw new GatewaySessionLostException(
                _client.SessionId,
                $"rollback verification failed: expected {prefixEnd} cached tokens after rolling back to the " +
                $"system prefix, but the gateway reports {cursor}.");
        }

        var rebasedSpans = new List<SessionTurnTokenSpan>(retainedTurns.Count);
        var rebasedMessages = new List<ChatMessage?>(retainedTurns.Count);
        var rebasedResponses = new List<string?>(retainedTurns.Count);

        try
        {
            for (int i = 0; i < retainedTurns.Count; i++)
            {
                var (userMessage, assistantResponse) = retainedTurns[i];
                ChatMessage[] turnMessages =
                [
                    userMessage,
                    new ChatMessage("assistant", assistantResponse)
                ];

                await commands.DecodeMessagesAsync(_client.SessionId, turnMessages, cancellationToken)
                    .ConfigureAwait(false);
                int turnEnd = await commands.GetTokenCountAsync(_client.SessionId, cancellationToken)
                    .ConfigureAwait(false);
                if (turnEnd <= cursor)
                {
                    throw new GatewaySessionLostException(
                        _client.SessionId,
                        $"re-decode verification failed for retained turn {i}: expected cached tokens " +
                        $"to advance beyond {cursor}, but the gateway reports {turnEnd}.");
                }

                rebasedSpans.Add(new SessionTurnTokenSpan(i, cursor, turnEnd));
                rebasedMessages.Add(userMessage);
                rebasedResponses.Add(assistantResponse);
                cursor = turnEnd;
            }
        }
        catch
        {
            _ledger.InvalidateTurns(cursor);
            throw;
        }

        _ledger.RebaselineTurns(cursor, rebasedSpans, rebasedMessages, rebasedResponses);
        return new ContextSurgeryResult(
            before,
            cursor,
            retainedStart - firstConversation,
            ContextSurgeryMechanism.RollbackRedecode);
    }

    private void RebaselineRetainedTurns(
        IReadOnlyList<SessionTurnTokenSpan> spans,
        int retainedStart,
        int removeCount,
        int verifiedPastTokens)
    {
        var rebasedSpans = new List<SessionTurnTokenSpan>();
        var messages = new List<ChatMessage?>();
        var responses = new List<string?>();
        for (int i = retainedStart; i < spans.Count; i++)
        {
            rebasedSpans.Add(new SessionTurnTokenSpan(
                rebasedSpans.Count,
                spans[i].StartPos - removeCount,
                spans[i].EndPos - removeCount));
            messages.Add(_ledger.TurnMessages[i]);
            responses.Add(_ledger.TurnResponses[i]);
        }

        _ledger.RebaselineTurns(verifiedPastTokens, rebasedSpans, messages, responses);
    }

    private List<ChatMessage> BuildDistillationMessages()
    {
        if (_options is null)
        {
            throw new InvalidOperationException("Compaction options are not configured.");
        }

        IReadOnlyList<SessionTurnTokenSpan> spans = _ledger.TurnSpans;
        int firstConversation = _ledger.PrefixEndPos is int prefixEnd && IsPrefixSpan(spans, prefixEnd) ? 1 : 0;
        var messages = new List<ChatMessage>();
        for (int i = firstConversation; i < spans.Count; i++)
        {
            ChatMessage? message = _ledger.TurnMessages[i];
            string? response = _ledger.TurnResponses[i];
            if (message is null || response is null)
            {
                throw new InvalidOperationException(
                    $"The transcript of turn {spans[i].TurnIndex} is incomplete, so compaction would " +
                    "fabricate context. Only turns captured through the ledger observer can be distilled.");
            }

            messages.Add(_options.DistillPromptFactory(
                $"{message.Role}: {message.Content}\nassistant: {response}"));
        }

        return messages;
    }

    private int ConversationTurnCount()
    {
        IReadOnlyList<SessionTurnTokenSpan> spans = _ledger.TurnSpans;
        int firstConversation = _ledger.PrefixEndPos is int prefixEnd && IsPrefixSpan(spans, prefixEnd) ? 1 : 0;
        return spans.Count - firstConversation;
    }

    private static bool IsPrefixSpan(IReadOnlyList<SessionTurnTokenSpan> spans, int prefixEnd) =>
        spans.Count > 0 && spans[0].StartPos == 0 && spans[0].EndPos == prefixEnd;

    private void EnsureLedgerMatchesServer(int actual)
    {
        if (actual != _ledger.PastTokens)
        {
            throw new GatewaySessionLostException(
                _client.SessionId,
                $"the ledger records {_ledger.PastTokens} cached tokens but the gateway reports {actual}. " +
                "The session was mutated outside this client.");
        }
    }

    private async Task<NativeModelDetails> ResolveModelDetailsAsync(CancellationToken cancellationToken)
    {
        string repoId = _connection.Options.LlmRepoId;
        if (string.IsNullOrWhiteSpace(repoId))
        {
            return await _telemetry.GetActiveModelDetailsAsync(cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<NativeModelDetails> loaded =
            await _telemetry.GetLoadedModelsDetailsAsync(cancellationToken).ConfigureAwait(false);
        return loaded.FirstOrDefault(d => string.Equals(d.RepoId, repoId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                $"Model '{repoId}' is not loaded on the gateway, so its hardware profile cannot be resolved.");
    }

    private async Task<IGatewaySessionCommands> ResolveCommandsAsync(CancellationToken cancellationToken)
    {
        HubConnection hub = await _connection.GetConnectedHubAsync(cancellationToken).ConfigureAwait(false);
        return _commandsFactory(new SurgerySessionScope(_client.SessionId, _connection.Options.LlmRepoId, hub));
    }

    private sealed record SurgerySessionScope(string SessionId, string RepoId, HubConnection Hub) : IChatSessionScope;
}
