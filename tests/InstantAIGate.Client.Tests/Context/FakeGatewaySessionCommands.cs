namespace InstantAIGate.Client.Tests.Context;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Context;

/// <summary>
/// Deterministic in-memory fake of the SDK session-commands seam.
/// WHY: the built-in strategies must be verifiable without a live SignalR hub;
/// this fake records every RPC, allows injecting per-method failures, and simulates
/// realistic server-side KV-cache mutations so verification paths can be exercised
/// end-to-end in unit tests.
/// </summary>
internal sealed class FakeGatewaySessionCommands : IGatewaySessionCommands
{
    private readonly List<string> _calls = new();

    /// <summary>Gets the ordered log of dispatched RPCs (method name plus arguments).</summary>
    public IReadOnlyList<string> Calls => _calls;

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
    public Task<int> GetTokenCountAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _calls.Add($"Count:{sessionId}");
        return GetTokenCountError is null
            ? Task.FromResult(TokenCount)
            : Task.FromException<int>(GetTokenCountError);
    }
}
