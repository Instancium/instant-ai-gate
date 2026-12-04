namespace InstantAIGate.Core.Dtos.Session;

using System;
using System.Threading;

/// <summary>
/// Disposable per-turn cancellation scope linking an explicit client stop request with an
/// external lifecycle token such as SignalR <c>ConnectionAborted</c>.
/// WHY: separates graceful client-requested stop (<see cref="IsTurnCancellationRequested"/>, which
/// emits a clean terminal delta with <c>FinishReason = "cancelled"</c> while preserving the session
/// and its KV-cache) from transport aborts or host shutdowns, and isolates concurrent
/// <c>CancelGeneration</c> calls from disposal without acquiring the session execution gate
/// (ADR-0001 G1).
/// </summary>
public sealed class TurnCancellationScope : IDisposable
{
    private readonly object _syncLock = new();
    private readonly CancellationTokenSource _turnCts;
    private readonly CancellationTokenSource _linkedCts;
    private readonly CancellationToken _linkedToken;
    private readonly Action? _onDispose;
    private volatile bool _turnCancellationRequested;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="TurnCancellationScope"/> class.
    /// </summary>
    /// <param name="externalToken">
    /// External cancellation token (for example, transport disconnect or caller cancellation)
    /// linked into <see cref="Token"/>.
    /// </param>
    /// <param name="onDispose">
    /// Optional cleanup callback invoked once when the scope is disposed to detach it from the
    /// owning session entry.
    /// </param>
    public TurnCancellationScope(CancellationToken externalToken = default, Action? onDispose = null)
    {
        _turnCts = new CancellationTokenSource();
        _linkedCts = externalToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(_turnCts.Token, externalToken)
            : CancellationTokenSource.CreateLinkedTokenSource(_turnCts.Token);
        _linkedToken = _linkedCts.Token;
        _onDispose = onDispose;
    }

    /// <summary>
    /// Gets the combined cancellation token observed by native prefill and token generation loops.
    /// Safe to read even after disposal because the token struct is cached on construction.
    /// </summary>
    public CancellationToken Token => _linkedToken;

    /// <summary>
    /// Gets a value indicating whether an explicit per-turn stop was requested via
    /// <see cref="RequestTurnCancellation"/>.
    /// </summary>
    public bool IsTurnCancellationRequested => _turnCancellationRequested;

    /// <summary>
    /// Signals graceful cancellation for the active turn without tearing down the session.
    /// Safe to invoke concurrently with <see cref="Dispose"/> from a parallel hub invocation.
    /// </summary>
    /// <returns>
    /// <c>true</c> if the turn cancellation signal was accepted; <c>false</c> if the scope had
    /// already been disposed.
    /// </returns>
    public bool RequestTurnCancellation()
    {
        CancellationTokenSource ctsToCancel;
        lock (_syncLock)
        {
            if (_disposed)
            {
                return false;
            }

            _turnCancellationRequested = true;
            ctsToCancel = _turnCts;
        }

        try
        {
            ctsToCancel.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Detaches the scope from its owning session and releases the underlying
    /// <see cref="CancellationTokenSource"/> instances. Idempotent.
    /// </summary>
    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        try
        {
            _onDispose?.Invoke();
        }
        finally
        {
            _linkedCts.Dispose();
            _turnCts.Dispose();
        }
    }
}
