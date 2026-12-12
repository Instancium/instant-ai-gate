namespace InstantAIGate.Client.Configuration;

using System;

/// <summary>
/// Configuration options for connecting to and authenticating with an InstantAIGate server.
/// Centralizing endpoint, identity, attachment staging, and model routing settings ensures all
/// capability clients share a consistent transport configuration.
/// </summary>
public sealed class GatewayOptions
{
    /// <summary>
    /// Gets or sets the base HTTP or HTTPS URL of the InstantAIGate server (for example, <c>http://localhost:5000</c>).
    /// </summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the relative SignalR hub path exposed by the gateway Data Plane.
    /// Defaults to <c>/hub/gateway</c>.
    /// </summary>
    public string HubPath { get; set; } = "/hub/gateway";

    /// <summary>
    /// Gets or sets the relative HTTP path for Claim-Check binary attachment uploads.
    /// Defaults to <c>/api/attachments</c>.
    /// </summary>
    public string AttachmentsPath { get; set; } = "/api/attachments";

    /// <summary>
    /// Gets or sets the optional byte threshold at or below which <see cref="Attachments.IGatewayAttachmentClient.PrepareAttachmentPartAsync(ReadOnlyMemory{byte}, string, System.Threading.CancellationToken)"/>
    /// may inline an attachment as <c>ImageBase64Content</c> directly over SignalR instead of
    /// issuing an HTTP Claim-Check upload.
    /// Set to <c>0</c> to always upload binary attachments over HTTP regardless of size.
    /// Defaults to 16,384 bytes (16 KiB).
    /// </summary>
    public int InlineAttachmentThresholdBytes { get; set; } = 16_384;

    /// <summary>
    /// Gets or sets the Bearer API key used to authenticate SignalR and HTTP requests with the gateway.
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the logical consumer identifier used as the prefix for generated session IDs.
    /// Prevents consumer-specific naming leaks and helps correlate server-side session telemetry.
    /// Defaults to <c>client</c>.
    /// </summary>
    public string ClientId { get; set; } = "client";

    /// <summary>
    /// Gets or sets the optional target repository identifier for embedding requests.
    /// When empty, the gateway resolves its active embedding model automatically.
    /// </summary>
    public string EmbeddingRepoId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the optional target repository identifier for generative chat requests.
    /// When empty, the gateway routes to its primary generative model.
    /// </summary>
    public string LlmRepoId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the optional expected embedding vector dimension used for lazy client-side validation.
    /// When specified, mismatches against the server model dimension fail fast instead of corrupting downstream vector stores.
    /// </summary>
    public int? ExpectedEmbeddingDimension { get; set; }

    /// <summary>
    /// Gets or sets the default KV-cache context policy used when creating chat clients without an explicit override.
    /// </summary>
    public ChatContextPolicy ContextPolicy { get; set; } = ChatContextPolicy.Stateless;

    /// <summary>
    /// Gets or sets the reconnect backoff delays used by SignalR automatic reconnection.
    /// </summary>
    public TimeSpan[] ReconnectDelays { get; set; } =
    [
        TimeSpan.Zero,
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30)
    ];

    /// <summary>
    /// Gets or sets the grace period the chat transport waits for a terminal stream marker
    /// (ReceiveTokenDelta with IsDone, ReceiveError, ReceiveContextOverflow, ReceiveSessionClosed)
    /// after the SendPromptDelta RPC returns normally, before failing the turn.
    /// WHY: RPC completion is not proof that all pushed callbacks were processed by the client.
    /// Completing the token channel on RPC return can silently drop in-flight tokens or swallow a
    /// terminal error (defect D5). The transport therefore treats the terminal marker as the
    /// authoritative end-of-stream signal and uses this grace only as a safety net against a server
    /// that returns without ever emitting a marker, converting a potential hang into a loud failure.
    /// In the normal path the marker arrives within milliseconds, so the grace is never exhausted.
    /// Defaults to 10 seconds.
    /// </summary>
    public TimeSpan StreamCompletionGracePeriod { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Validates the required configuration values and throws an <see cref="InvalidOperationException"/>
    /// if the options cannot produce a valid authenticated gateway connection.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <see cref="BaseUrl"/> is invalid, <see cref="HubPath"/> or <see cref="AttachmentsPath"/>
    /// is empty, <see cref="InlineAttachmentThresholdBytes"/> is negative, <see cref="ApiKey"/> is missing,
    /// <see cref="ClientId"/> is empty, <see cref="ExpectedEmbeddingDimension"/> is non-positive, or
    /// <see cref="StreamCompletionGracePeriod"/> is non-positive.
    /// </exception>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl) || !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("GatewayOptions.BaseUrl must be a valid absolute URI.");
        }

        if (string.IsNullOrWhiteSpace(HubPath))
        {
            throw new InvalidOperationException("GatewayOptions.HubPath must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(AttachmentsPath))
        {
            throw new InvalidOperationException("GatewayOptions.AttachmentsPath must not be empty.");
        }

        if (InlineAttachmentThresholdBytes < 0)
        {
            throw new InvalidOperationException("GatewayOptions.InlineAttachmentThresholdBytes must not be negative.");
        }

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException("GatewayOptions.ApiKey must be configured.");
        }

        if (string.IsNullOrWhiteSpace(ClientId))
        {
            throw new InvalidOperationException("GatewayOptions.ClientId must not be empty.");
        }

        if (ExpectedEmbeddingDimension is <= 0)
        {
            throw new InvalidOperationException("GatewayOptions.ExpectedEmbeddingDimension must be positive when specified.");
        }

        if (StreamCompletionGracePeriod <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("GatewayOptions.StreamCompletionGracePeriod must be positive.");
        }
    }

    /// <summary>
    /// Combines <see cref="BaseUrl"/> and <see cref="HubPath"/> into the absolute SignalR hub <see cref="Uri"/>.
    /// </summary>
    /// <returns>The resolved absolute hub URI.</returns>
    public Uri GetHubUrl()
    {
        Validate();
        var trimmedBase = BaseUrl.TrimEnd('/');
        var normalizedPath = HubPath.StartsWith('/') ? HubPath : "/" + HubPath;
        return new Uri($"{trimmedBase}{normalizedPath}", UriKind.Absolute);
    }

    /// <summary>
    /// Combines <see cref="BaseUrl"/> and <see cref="AttachmentsPath"/> into the absolute HTTP
    /// Claim-Check upload <see cref="Uri"/>.
    /// </summary>
    /// <returns>The resolved absolute attachments endpoint URI.</returns>
    public Uri GetAttachmentsUrl()
    {
        Validate();
        var trimmedBase = BaseUrl.TrimEnd('/');
        var normalizedPath = AttachmentsPath.StartsWith('/') ? AttachmentsPath : "/" + AttachmentsPath;
        return new Uri($"{trimmedBase}{normalizedPath}", UriKind.Absolute);
    }
}