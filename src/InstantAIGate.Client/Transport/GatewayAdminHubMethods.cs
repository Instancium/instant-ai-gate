namespace InstantAIGate.Client.Transport;

using InstantAIGate.Core.Interfaces.Hub;

/// <summary>
/// Centralizes Admin Plane hub method and client callback names to eliminate magic strings
/// and guarantee compile-time alignment with <see cref="IGatewayHubAdmin"/>.
/// WHY A SEPARATE TABLE: admin names are resolved through nameof on the admin contract, so a
/// server-side rename breaks the build here rather than producing a silent runtime miss, and
/// the Data Plane table stays untouched.
/// </summary>
internal static class GatewayAdminHubMethods
{
    internal const string GetDashboardSnapshotAsync = nameof(IGatewayHubAdmin.GetDashboardSnapshotAsync);
    internal const string GetActiveSessionsAsync = nameof(IGatewayHubAdmin.GetActiveSessionsAsync);
    internal const string GetQueueMetricsAsync = nameof(IGatewayHubAdmin.GetQueueMetricsAsync);
    internal const string SubscribeToDashboardTelemetry = nameof(IGatewayHubAdmin.SubscribeToDashboardTelemetry);
    internal const string UnsubscribeFromDashboardTelemetry = nameof(IGatewayHubAdmin.UnsubscribeFromDashboardTelemetry);

    /// <summary>
    /// Server-to-client push callback carrying one aggregated snapshot per broadcast tick.
    /// Declared as a literal because the callback contract lives in the server host, not in Core.
    /// </summary>
    internal const string ReceiveDashboardTelemetry = "ReceiveDashboardTelemetry";
}
