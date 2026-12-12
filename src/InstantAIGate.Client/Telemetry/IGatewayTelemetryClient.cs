namespace InstantAIGate.Client.Telemetry;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Core.Dtos.Status;

/// <summary>
/// Read-only Data Plane telemetry contract for inspecting gateway readiness, loaded models,
/// live hardware headroom, and per-session KV-cache token consumption without exposing
/// administrative mutations.
/// </summary>
public interface IGatewayTelemetryClient
{
    /// <summary>
    /// Retrieves an immutable snapshot of the gateway's operational state.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the status query.</param>
    /// <returns>The current <see cref="GatewayStatusDetails"/> snapshot.</returns>
    Task<GatewayStatusDetails> GetGatewayStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves hardware and configuration details for the primary active chat model.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the query.</param>
    /// <returns>Details of the primary active model.</returns>
    Task<NativeModelDetails> GetActiveModelDetailsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves details for all models currently loaded in the gateway VRAM pool.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the query.</param>
    /// <returns>A read-only list of loaded <see cref="NativeModelDetails"/> entries.</returns>
    Task<IReadOnlyList<NativeModelDetails>> GetLoadedModelsDetailsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves live read-only GPU VRAM and host RAM headroom plus pressure warnings on the Data Plane.
    /// WHY DATA PLANE: lets consumers observe free VRAM and warn users or tune client-side image budgets
    /// without requiring Admin Plane credentials.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the query.</param>
    /// <returns>The current <see cref="GatewayResourceHeadroom"/> snapshot.</returns>
    Task<GatewayResourceHeadroom> GetResourceHeadroomAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            $"'{GetType().FullName}' does not implement {nameof(GetResourceHeadroomAsync)}.");

    /// <summary>
    /// Retrieves the current token count cached in the specified session's KV-cache.
    /// </summary>
    /// <param name="sessionId">The unique session identifier.</param>
    /// <param name="cancellationToken">A token to cancel the query.</param>
    /// <returns>The number of tokens currently stored in the session KV-cache.</returns>
    Task<int> GetSessionTokenCountAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Yields the current operational status immediately and streams every subsequent transition
    /// pushed by the gateway until cancelled or the connection closes.
    /// </summary>
    /// <param name="cancellationToken">A token to stop watching.</param>
    /// <returns>Asynchronous stream of <see cref="GatewayStatusDetails"/> snapshots.</returns>
    IAsyncEnumerable<GatewayStatusDetails> WatchStatusAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            $"'{GetType().FullName}' does not implement {nameof(WatchStatusAsync)}.");
}