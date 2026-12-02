namespace InstantAIGate.Client.Transport;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Connection-scoped mutual exclusion gate for streaming chat turns.
/// WHY: the gateway reports operational failures through the ReceiveError callback whose payload
/// is a bare string with no session identifier (wire contract limitation tracked as G2). With a
/// single shared <see cref="IGatewayConnection"/> multiplexing several chat clients, two concurrent
/// streaming turns would each subscribe to ReceiveError, and an error raised by one session would
/// fault the other session's channel. Until a structured error envelope ships (G2), this gate
/// guarantees that at most one streaming turn per connection is active, so the sole ReceiveError
/// subscriber always belongs to the turn that caused it.
/// LIMITATION: streaming turns on the same connection are serialized; independent connections remain
/// fully parallel. Embedding and telemetry RPCs fault their own invocations and do not use ReceiveError,
/// so they are unaffected by this gate.
/// The gate intentionally does not implement IDisposable: it never touches SemaphoreSlim.AvailableWaitHandle,
/// so no OS wait handle is allocated, and its lifetime is tied to the owning connection through
/// <see cref="ConnectionTurnGateRegistry"/>.
/// </summary>
internal sealed class ConnectionTurnGate
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    /// <summary>
    /// Acquires the exclusive streaming slot for the connection, waiting asynchronously while another
    /// turn is in flight. Dispose the returned lease to release the slot; disposal is idempotent.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the wait.</param>
    /// <returns>A lease whose disposal releases the slot exactly once.</returns>
    /// <exception cref="OperationCanceledException">The wait was cancelled before the slot became available.</exception>
    public async Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default)
    {
        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Lease(_semaphore);
    }

    private sealed class Lease : IDisposable
    {
        private SemaphoreSlim? _semaphore;

        public Lease(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose()
        {
            // WHY Interlocked: double disposal must never over-release the semaphore,
            // which would silently admit two concurrent ReceiveError subscribers.
            SemaphoreSlim? semaphore = Interlocked.Exchange(ref _semaphore, null);
            semaphore?.Release();
        }
    }
}
