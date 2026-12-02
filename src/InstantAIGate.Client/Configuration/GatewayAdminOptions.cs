namespace InstantAIGate.Client.Configuration;

using System;

/// <summary>
/// Configuration for the optional read-only Admin Plane connection consumed by
/// <see cref="Telemetry.IGatewayDiagnosticsClient"/>.
/// WHY SEPARATE FROM <see cref="GatewayOptions"/>: administrative telemetry requires an Admin-role
/// API key, while Data Plane consumers must never be forced to possess one. Keeping the options
/// (and therefore the DI registration) separate makes admin diagnostics strictly opt-in and keeps
/// the admin credential out of the default client configuration path.
/// </summary>
public sealed class GatewayAdminOptions
{
    /// <summary>
    /// Gets or sets the base HTTP or HTTPS URL of the InstantAIGate server
    /// (for example, <c>http://localhost:5000</c>).
    /// </summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the relative hub path exposing the administrative methods.
    /// WHY NO DEFAULT: the path is owned by server configuration. Inventing a client-side default
    /// would silently target a wrong endpoint on deployments that remap the hub. The current server
    /// hosts admin methods on the same hub as the Data Plane and separates them by API key role,
    /// so this value is supplied explicitly by the consumer from server configuration.
    /// </summary>
    public string AdminHubPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Bearer API key carrying the Admin role, as configured by
    /// <c>InstantAIGate:AdminApiKey</c> (or <c>Gateway:AdminApiKey</c>) on the server.
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the reconnect backoff delays used by SignalR automatic reconnection.
    /// An empty array selects the built-in fallback backoff, mirroring Data Plane behavior.
    /// </summary>
    public TimeSpan[] ReconnectDelays { get; set; } = [];

    /// <summary>
    /// Validates the required configuration values so an unauthenticated or misrouted admin
    /// connection fails fast at startup instead of surfacing as a silent telemetry outage.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <see cref="BaseUrl"/> is not an absolute URI, <see cref="AdminHubPath"/> is empty,
    /// or <see cref="ApiKey"/> is missing.
    /// </exception>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl) || !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("GatewayAdminOptions.BaseUrl must be a valid absolute URI.");
        }

        if (string.IsNullOrWhiteSpace(AdminHubPath))
        {
            throw new InvalidOperationException(
                "GatewayAdminOptions.AdminHubPath must be configured from the server's hub mapping.");
        }

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException(
                "GatewayAdminOptions.ApiKey must be configured with an Admin-role key.");
        }
    }

    /// <summary>
    /// Combines <see cref="BaseUrl"/> and <see cref="AdminHubPath"/> into the absolute hub URI,
    /// normalizing the separator so both <c>hub/gateway</c> and <c>/hub/gateway</c> are accepted.
    /// </summary>
    /// <returns>The resolved absolute admin hub URI.</returns>
    public Uri GetHubUrl()
    {
        Validate();
        string trimmedBase = BaseUrl.TrimEnd('/');
        string normalizedPath = AdminHubPath.StartsWith('/') ? AdminHubPath : "/" + AdminHubPath;
        return new Uri($"{trimmedBase}{normalizedPath}", UriKind.Absolute);
    }
}
