namespace InstantAIGate.Client.DependencyInjection;

using System;
using InstantAIGate.Client.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>
/// Opt-in registration for the model download progress watch capability.
/// WHY SEPARATE FROM <see cref="ServiceCollectionExtensions.AddInstantAIGateClient"/>: download
/// observation is only needed by installers and first-run flows, so it is registered explicitly and
/// reuses the existing Data Plane connection rather than adding a transport to every consumer.
/// </summary>
public static class ModelTransferServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IModelTransferClient"/> as a singleton over the shared
    /// <see cref="Transport.IGatewayConnection"/>. Requires <c>AddInstantAIGateClient</c> to have
    /// registered the connection and logging.
    /// </summary>
    /// <param name="services">The target <see cref="IServiceCollection"/>.</param>
    /// <returns>The updated <see cref="IServiceCollection"/> for fluent chaining.</returns>
    public static IServiceCollection AddInstantAIGateModelTransfer(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IModelTransferClient, GatewayModelTransferClient>();
        return services;
    }
}
