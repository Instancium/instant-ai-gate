namespace InstantAIGate.Client.Telemetry;

using System.Collections.Generic;
using System.Threading;
using InstantAIGate.Core.Dtos.Status;

/// <summary>
/// Data Plane capability for observing model download progress as a push stream.
/// WHY PUSH: the gateway already broadcasts <c>ReceiveGatewayStatus</c> on every state transition,
/// so a consumer (installer, first-run UI) can render live progress without polling
/// <c>GetGatewayStatus</c>. The stream completes when the target model reaches readiness or faults,
/// and the server-side subscription is released when the enumerator is disposed or cancelled.
/// </summary>
public interface IModelTransferClient
{
    /// <summary>
    /// Streams gateway status snapshots for a model download, yielding each transition as it is
    /// pushed by the server. The first element reflects the current snapshot at subscription time.
    /// </summary>
    /// <param name="repoId">The model repository identifier to watch.</param>
    /// <param name="cancellationToken">A token to cancel the watch and release the subscription.</param>
    /// <returns>
    /// An asynchronous stream of <see cref="GatewayStatusDetails"/> snapshots, completing when the
    /// model becomes ready or faulted.
    /// </returns>
    IAsyncEnumerable<GatewayStatusDetails> WatchDownloadAsync(
        string repoId,
        CancellationToken cancellationToken = default);
}
