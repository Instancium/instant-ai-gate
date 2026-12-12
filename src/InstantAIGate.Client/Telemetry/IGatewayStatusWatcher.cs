namespace InstantAIGate.Client.Telemetry;

using System.Collections.Generic;
using System.Threading;
using InstantAIGate.Core.Dtos.Status;

/// <summary>
/// Push-based observer for global gateway operational transitions (<c>ReceiveGatewayStatus</c>).
/// WHY: <see cref="IModelTransferClient"/> filters status updates to a single downloading <c>repoId</c>,
/// whereas shells and status monitors need unfiltered live readiness transitions without polling.
/// </summary>
public interface IGatewayStatusWatcher
{
    /// <summary>
    /// Yields the current operational status immediately and streams every subsequent transition
    /// pushed by the gateway until cancelled or the connection closes.
    /// </summary>
    /// <param name="cancellationToken">A token to stop watching.</param>
    /// <returns>Asynchronous stream of <see cref="GatewayStatusDetails"/> snapshots.</returns>
    IAsyncEnumerable<GatewayStatusDetails> WatchStatusAsync(CancellationToken cancellationToken = default);
}