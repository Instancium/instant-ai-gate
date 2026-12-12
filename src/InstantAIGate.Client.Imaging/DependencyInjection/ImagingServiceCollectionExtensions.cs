namespace InstantAIGate.Client.Imaging.DependencyInjection;

using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>
/// Dependency injection registration extensions for <c>InstantAIGate.Client.Imaging</c>.
/// WHY SEPARATE PACKAGE: isolates native SkiaSharp dependencies from consumers that only use
/// text or embedding capabilities of <c>InstantAIGate.Client</c>.
/// </summary>
public static class ImagingServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="SkiaImageContextCompressor"/> as the singleton
    /// <see cref="IImageContextCompressor"/> implementation.
    /// </summary>
    /// <param name="services">The target <see cref="IServiceCollection"/>.</param>
    /// <returns>The updated <see cref="IServiceCollection"/> for fluent chaining.</returns>
    public static IServiceCollection AddInstantAIGateImaging(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IImageContextCompressor, SkiaImageContextCompressor>();
        return services;
    }
}