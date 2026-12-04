namespace InstantAIGate.Client.Tests.Context;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Context;
using InstantAIGate.Core.Dtos.Inference;

/// <summary>
/// Deterministic in-memory fake of the SDK session-commands seam.
/// WHY: the built-in strategies and surgery orchestrator must be verifiable without a live
/// SignalR hub; this fake records every RPC, allows injecting per-method failures, and simulates
/// realistic server-side KV-cache mutations (rollback, shift, and pure message prefill) so
/// verification paths can be exercised end-to-end in unit tests.
/// </summary>
internal sealed class FakeGatewaySessionCommands : IGatewaySessionCommands
{
    private readonly List<string> _calls = new();
    private readonly List<IReadOnlyList<ChatMessage>> _decodedBatches = new();
    private int _decodeCallCount;

    /// <summary>Gets the ordered log of dispatched RPCs (method name plus arguments).</summary>
    public IReadOnlyList<string> Calls => _calls;

    /// <summary>Gets the ordered message batches submitted through <see cref="DecodeMessagesAsync"/>.</summary>
    public IReadOnlyList<IReadOnlyList<ChatMessage>> DecodedBatches => _decodedBatches;

    /// <summary>Gets or sets the simulated transport connection identity.</summary>
    public string? ConnectionId { get; set; } = "connection-1";

    /// <summary>Gets or sets the simulated server-side cached token count.</summary>
    public int TokenCount { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether rollback truncates <see cref="TokenCount"/>
    /// like the real server. Set to <c>false</c> to simulate a failed rollback.
    /// </summary>
    public bool TruncateOnRollback { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether shift reduces <see cref="TokenCount"/>
    /// like the real server. Set to <c>false</c> to simulate a failed shift.
    /// </summary>
    public bool ReduceOnShift { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether <see cref="DecodeMessagesAsync"/> advances
    /// <see cref="TokenCount"/> by <see cref="TokensPerDecode"/>. Set to <c>false</c> to simulate
    /// a verification mismatch where prefill did not advance the server cursor.
    /// </summary>
    public bool AdvanceOnDecode { get; set; } = true;

    /// <summary>
    /// Gets or sets the number of tokens added to <see cref="TokenCount"/> per successful
    /// <see cref="DecodeMessagesAsync"/> call when <see cref="AdvanceOnDecode"/> is <c>true</c>.
    /// </summary>
    public int TokensPerDecode { get; set; } = 25;

    /// <summary>Gets or sets an optional failure injected into JoinAsync.</summary>
    public Exception? JoinError { get; set; }

    /// <summary>Gets or sets an optional failure injected into LeaveAsync.</summary>
    public Exception? LeaveError { get; set; }

    /// <summary>Gets or sets an optional failure injected into DestroyAsync.</summary>
    public Exception? DestroyError { get; set; }

    /// <summary>Gets or sets an optional failure injected into RollbackAsync.</summary>
    public Exception? RollbackError { get; set; }

    /// <summary>Gets or sets an optional failure injected into ShiftAsync.</summary>
    public Exception? ShiftError { get; set; }

    /// <summary>Gets or sets an optional failure injected into DecodeMessagesAsync.</summary>
    public Exception? DecodeError { get; set; }

    /// <summary>
    /// Gets or sets an optional per-call failure factory invoked with the 1-based decode call index,
    /// enabling tests to inject a mid-redecode error after earlier turns succeeded.
    /// </summary>
    public Func<int, Exception?>? DecodeErrorFactory { get; set; }

    /// <summary>Gets or sets an optional failure injected into GetTokenCountAsync.</summary>
    public Exception? GetTokenCountError { get; set; }

    /// <inheritdoc />
    public Task JoinAsync(string sessionId, string repoId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _calls.Add($"Join:{sessionId}:{repoId}");
        return JoinError is null ? Task.CompletedTask : Task.FromException(JoinError);
    }

    /// <inheritdoc />
    public Task LeaveAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _calls.Add($"Leave:{sessionId}");
        if (LeaveError is null)
        {
            TokenCount = 0;
        }

        return LeaveError is null ? Task.CompletedTask : Task.FromException(LeaveError);
    }

    /// <inheritdoc />
    public Task DestroyAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _calls.Add($"Destroy:{sessionId}");
        if (DestroyError is null)
        {
            TokenCount = 0;
        }

        return DestroyError is null ? Task.CompletedTask : Task.FromException(DestroyError);
    }

    /// <inheritdoc />
    public Task RollbackAsync(string sessionId, int targetPosition, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _calls.Add($"Rollback:{sessionId}:{targetPosition}");
        if (RollbackError is not null)
        {
            return Task.FromException(RollbackError);
        }

        if (TruncateOnRollback)
        {
            TokenCount = Math.Min(TokenCount, targetPosition);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ShiftAsync(string sessionId, int startPos, int count, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _calls.Add($"Shift:{sessionId}:{startPos}:{count}");
        if (ShiftError is not null)
        {
            return Task.FromException(ShiftError);
        }

        if (ReduceOnShift)
        {
            TokenCount = Math.Max(0, TokenCount - count);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DecodeMessagesAsync(
        string sessionId,
        IReadOnlyList<ChatMessage> messages,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int callIndex = ++_decodeCallCount;
        _calls.Add($"Decode:{sessionId}:{messages.Count}");
        _decodedBatches.Add(messages);

        Exception? error = DecodeErrorFactory?.Invoke(callIndex) ?? DecodeError;
        if (error is not null)
        {
            return Task.FromException(error);
        }

        if (AdvanceOnDecode)
        {
            TokenCount += TokensPerDecode;
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<int> GetTokenCountAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _calls.Add($"Count:{sessionId}");
        return GetTokenCountError is null
            ? Task.FromResult(TokenCount)
            : Task.FromException<int>(GetTokenCountError);
    }
}

