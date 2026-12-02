namespace InstantAIGate.Client.Telemetry;

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Status;

/// <summary>
/// Read-only Admin Plane diagnostics contract exposing hardware memory, per-session throughput,
/// and queue telemetry that the Data Plane deliberately does not surface.
/// WHY A SEPARATE CONTRACT: these methods require the GatewayAdmin policy, so they are registered
/// through an explicit opt-in with an Admin-role key and never leak into Data Plane consumers.
/// Control Plane mutations (model load/swap/unload, VRAM purge, force-kill, queue limits) are
/// intentionally out of scope: this contract only observes.
/// </summary>
public interface IGatewayDiagnosticsClient
{
    /// <summary>
    /// Retrieves a full point-in-time snapshot combining gateway status, inference metrics,
    /// host hardware counters, loaded model pools, and active sessions.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the query.</param>
    /// <returns>The complete dashboard telemetry snapshot.</returns>
    Task<DashboardTelemetrySnapshot> GetDashboardSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves live telemetry for all active and grace-period sessions, including cached token
    /// counts and prompt/eval throughput unavailable on the Data Plane.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the query.</param>
    /// <returns>A read-only list of session telemetry snapshots.</returns>
    Task<IReadOnlyList<SessionTelemetryDto>> GetActiveSessionsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves current inference queue telemetry: active context leases, pending requests,
    /// and the enforced queue ceiling.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the query.</param>
    /// <returns>The current queue metrics.</returns>
    Task<InferenceMetrics> GetQueueMetricsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams the server's periodic dashboard broadcast instead of polling.
    /// WHY PUSH: the server already aggregates a snapshot on a fixed timer; subscribing consumes
    /// that broadcast at its native cadence with zero additional RPCs. The implementation owns
    /// subscribe/unsubscribe and releases the server-side subscription when the enumerator is
    /// disposed or cancelled, so an abandoned stream cannot leak a telemetry group member.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the subscription and end the stream.</param>
    /// <returns>An asynchronous stream of dashboard telemetry snapshots.</returns>
    IAsyncEnumerable<DashboardTelemetrySnapshot> WatchDashboardAsync(CancellationToken cancellationToken = default);
}
