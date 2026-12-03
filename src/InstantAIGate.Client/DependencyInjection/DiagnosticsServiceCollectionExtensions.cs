namespace InstantAIGate.Client.DependencyInjection;

using System;
using InstantAIGate.Client.Configuration;
using InstantAIGate.Client.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>
/// Opt-in registration for the read-only Admin Plane diagnostics capability.
/// WHY SEPARATE FROM <see cref="ServiceCollectionExtensions.AddInstantAIGateClient"/>: admin
/// telemetry needs an Admin-role key and its own transport. Folding it into the default registration
/// would force every Data Plane consumer to configure an admin credential they must not possess.
/// </summary>
public static class DiagnosticsServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="GatewayAdminOptions"/> and <see cref="IGatewayDiagnosticsClient"/> as a
    /// singleton owning a dedicated admin connection.
    /// </summary>
    /// <param name="services">The target <see cref="IServiceCollection"/>.</param>
    /// <param name="configure">Callback used to configure <see cref="GatewayAdminOptions"/>.</param>
    /// <returns>The updated <see cref="IServiceCollection"/> for fluent chaining.</returns>
    public static IServiceCollection AddInstantAIGateDiagnostics(
        this IServiceCollection services,
        Action<GatewayAdminOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddOptions<GatewayAdminOptions>()
            .Configure(configure)
            .PostConfigure(options => options.Validate());

        services.TryAddSingleton<IGatewayDiagnosticsClient, GatewayDiagnosticsClient>();
        return services;
    }
}
