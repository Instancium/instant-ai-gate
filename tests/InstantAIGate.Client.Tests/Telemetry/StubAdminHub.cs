namespace InstantAIGate.Client.Tests.Telemetry;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Status;
using Microsoft.AspNetCore.SignalR;

/// <summary>
/// Typed admin push contract used by the stub so payload shapes are compile-checked.
/// </summary>
public interface IStubAdminClient
{
    /// <summary>Delivers one aggregated dashboard snapshot.</summary>
    Task ReceiveDashboardTelemetry(DashboardTelemetrySnapshot snapshot);
}

/// <summary>
/// Shared admin stub state. WHY OUTSIDE THE HUB: SignalR creates a hub instance per invocation,
/// so scripted payloads and the subscriber census must outlive individual invocations.
/// </summary>
public sealed class StubAdminState
{
    private readonly ConcurrentDictionary<string, byte> _subscribers = new(StringComparer.Ordinal);

    /// <summary>Gets the number of connections currently subscribed to telemetry broadcasts.</summary>
    public int SubscriberCount => _subscribers.Count;

    /// <summary>Gets or sets the snapshot returned by queries and the initial subscription push.</summary>
    public DashboardTelemetrySnapshot Snapshot { get; set; } = new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        GatewayStatus = new GatewayStatusDetails { Status = GatewayOperationalStatus.Ready },
        InferenceMetrics = new InferenceMetrics(0, 0),
        Hardware = new HardwareMetricsDto()
    };

    /// <summary>Gets or sets the session telemetry returned by the active-sessions query.</summary>
    public IReadOnlyList<SessionTelemetryDto> Sessions { get; set; } = [];

    /// <summary>Gets or sets the queue metrics returned by the queue query.</summary>
    public InferenceMetrics Metrics { get; set; } = new(0, 0) { MaxQueueSize = 64 };

    internal bool TrySubscribe(string connectionId) => _subscribers.TryAdd(connectionId, 0);

    internal void Unsubscribe(string connectionId) => _subscribers.TryRemove(connectionId, out _);
}

/// <summary>
/// In-process admin hub exposing exactly the read-only diagnostics surface the SDK wraps.
/// Method names match <c>IGatewayHubAdmin</c> so the SDK's nameof-derived constants resolve unchanged.
/// </summary>
public sealed class StubAdminHub : Hub<IStubAdminClient>
{
    /// <summary>Broadcast group used by the fixture to emit telemetry ticks.</summary>
    public const string TelemetryGroupName = "stub-admin-telemetry";

    private readonly StubAdminState _state;

    /// <summary>
    /// Initializes a new instance of the <see cref="StubAdminHub"/> class.
    /// </summary>
    /// <param name="state">The shared scripted state.</param>
    public StubAdminHub(StubAdminState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _state = state;
    }

    /// <summary>Returns the scripted dashboard snapshot.</summary>
    public Task<DashboardTelemetrySnapshot> GetDashboardSnapshotAsync() => Task.FromResult(_state.Snapshot);

    /// <summary>Returns the scripted session telemetry.</summary>
    public Task<IReadOnlyList<SessionTelemetryDto>> GetActiveSessionsAsync() => Task.FromResult(_state.Sessions);

    /// <summary>Returns the scripted queue metrics.</summary>
    public Task<InferenceMetrics> GetQueueMetricsAsync() => Task.FromResult(_state.Metrics);

    /// <summary>
    /// Subscribes the caller and immediately pushes one snapshot, mirroring the real hub so tests
    /// can rely on a deterministic first element without polling.
    /// </summary>
    public async Task SubscribeToDashboardTelemetry()
    {
        _state.TrySubscribe(Context.ConnectionId);
        await Groups.AddToGroupAsync(Context.ConnectionId, TelemetryGroupName);
        await Clients.Caller.ReceiveDashboardTelemetry(_state.Snapshot);
    }

    /// <summary>Unsubscribes the caller from telemetry broadcasts.</summary>
    public Task UnsubscribeFromDashboardTelemetry()
    {
        _state.Unsubscribe(Context.ConnectionId);
        return Groups.RemoveFromGroupAsync(Context.ConnectionId, TelemetryGroupName);
    }

    /// <inheritdoc />
    public override Task OnDisconnectedAsync(Exception? exception)
    {
        _state.Unsubscribe(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
}
