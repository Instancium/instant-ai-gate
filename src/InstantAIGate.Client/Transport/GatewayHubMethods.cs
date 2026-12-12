namespace InstantAIGate.Client.Transport;

using InstantAIGate.Core.Interfaces.Hub;

/// <summary>
/// Centralizes SignalR hub method and client callback names to eliminate magic strings
/// and guarantee compile-time alignment with <see cref="IGatewayHub"/>.
/// WHY CALLBACK NAMES ARE LITERALS: server-to-client callbacks are declared by the host's
/// client contract, which is not part of the Core package, so nameof cannot be applied to them.
/// Keeping them here still gives every SDK component a single source of truth for the wire contract.
/// </summary>
internal static class GatewayHubMethods
{
    internal const string JoinSession = nameof(IGatewayHub.JoinSession);
    internal const string LeaveSession = nameof(IGatewayHub.LeaveSession);
    internal const string DestroySession = nameof(IGatewayHub.DestroySession);
    internal const string SendPromptDelta = nameof(IGatewayHub.SendPromptDelta);
    internal const string CancelGeneration = nameof(IGatewayHub.CancelGeneration);
    internal const string RollbackSession = nameof(IGatewayHub.RollbackSession);
    internal const string ShiftSessionCache = nameof(IGatewayHub.ShiftSessionCache);
    internal const string DecodeSessionMessages = nameof(IGatewayHub.DecodeSessionMessages);
    internal const string GetSessionTokenCount = nameof(IGatewayHub.GetSessionTokenCount);
    internal const string GetGatewayStatus = nameof(IGatewayHub.GetGatewayStatus);
    internal const string GetActiveModelDetailsAsync = nameof(IGatewayHub.GetActiveModelDetailsAsync);
    internal const string GetLoadedModelsDetailsAsync = nameof(IGatewayHub.GetLoadedModelsDetailsAsync);
    internal const string GetResourceHeadroomAsync = nameof(IGatewayHub.GetResourceHeadroomAsync);
    internal const string GenerateEmbeddingsAsync = nameof(IGatewayHub.GenerateEmbeddingsAsync);
    internal const string GetEmbeddingDimensionAsync = nameof(IGatewayHub.GetEmbeddingDimensionAsync);
    internal const string SubscribeToModelDownload = nameof(IGatewayHub.SubscribeToModelDownload);
    internal const string UnsubscribeFromModelDownload = nameof(IGatewayHub.UnsubscribeFromModelDownload);
    internal const string ReceiveTokenDelta = "ReceiveTokenDelta";
    internal const string ReceiveError = "ReceiveError";
    internal const string ReceiveContextOverflow = "ReceiveContextOverflow";
    internal const string ReceiveSessionClosed = "ReceiveSessionClosed";

    /// <summary>
    /// Operational status push emitted on connect and on every gateway state transition.
    /// WHY SUBSCRIBE INSTEAD OF POLL: the server already broadcasts transitions immediately,
    /// so a client-side cache fed by this callback removes a readiness RPC from every turn
    /// without introducing staleness, and the model transfer watch consumes download progress
    /// from the same push without a second channel.
    /// </summary>
    internal const string ReceiveGatewayStatus = "ReceiveGatewayStatus";
}