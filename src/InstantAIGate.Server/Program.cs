namespace InstantAIGate.Server;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Native.DependencyInjection;
using InstantAIGate.Server.Configuration;
using InstantAIGate.Server.Diagnostics;
using InstantAIGate.Server.Endpoints;
using InstantAIGate.Server.Hubs;
using InstantAIGate.Server.Middleware;
using InstantAIGate.Server.Services.Attachments;
using InstantAIGate.Server.Services.Workers;
using InstantAIGate.SSR.DependencyInjection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Channels;

public class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.Host.UseWindowsService(options =>
        {
            options.ServiceName = "InstantAIGate.Server";
        });

        builder.Services.Configure<StorageSettings>(
            builder.Configuration.GetSection("InstantAIGate:Storage"));
        builder.Services.Configure<SessionSettings>(
            builder.Configuration.GetSection(SessionSettings.SectionName));
        builder.Services.Configure<KvCacheOffloadSettings>(
            builder.Configuration.GetSection(KvCacheOffloadSettings.SectionName));
        builder.Services.Configure<AttachmentStorageOptions>(
            builder.Configuration.GetSection(AttachmentStorageOptions.SectionName));
        builder.Services.Configure<ResourceGuardSettings>(
            builder.Configuration.GetSection(ResourceGuardSettings.SectionName));

        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("GatewayAdmin", policy => policy.RequireRole("Admin"));
            options.AddPolicy("GatewayUser", policy => policy.RequireRole("User", "Admin"));
        });

        builder.Services.AddHealthChecks()
            .AddCheck<ModelReadyHealthCheck>("model_ready");

        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IAttachmentStore, InMemoryAttachmentStore>();
        builder.Services.AddSingleton<IAttachmentContentResolver, AttachmentContentResolver>();
        builder.Services.AddHostedService<AttachmentCleanupWorker>();

        builder.Services.AddInstantAIGateInference();
        builder.Services.AddInstantAIGateSSR();

        var gatewayTransportOptions = builder.Configuration
            .GetSection("InstantAIGate:Gateway")
            .Get<GatewayTransportOptions>() ?? new GatewayTransportOptions();

        builder.Services.AddSignalR(options =>
        {
            options.MaximumReceiveMessageSize = gatewayTransportOptions.GetEffectiveReceiveMessageSize();
            options.MaximumParallelInvocationsPerClient = gatewayTransportOptions.GetEffectiveParallelInvocationsPerClient();
            options.KeepAliveInterval = gatewayTransportOptions.GetEffectiveKeepAliveInterval();
            options.ClientTimeoutInterval = gatewayTransportOptions.GetEffectiveClientTimeout();
            options.EnableDetailedErrors = gatewayTransportOptions.EnableDetailedErrors;
        });

        var signalRLoggerProvider = new SignalRLoggerProvider();
        builder.Services.AddSingleton<ILoggerProvider>(signalRLoggerProvider);
        builder.Services.AddHostedService(sp => signalRLoggerProvider);
        builder.Services.AddHostedService<MetricsBroadcasterWorker>();

        var downloadChannel = Channel.CreateUnbounded<DownloadJob>();
        builder.Services.AddSingleton<ChannelWriter<DownloadJob>>(downloadChannel.Writer);
        builder.Services.AddSingleton<ChannelReader<DownloadJob>>(downloadChannel.Reader);
        builder.Services.AddHostedService<ModelDownloadWorker>();

        builder.Services.Configure<StartupModelSettings>(
            builder.Configuration.GetSection("InstantAIGate:StartupModel"));
        builder.Services.AddSingleton<HardwareProfilePolicy>();
        builder.Services.AddHostedService<ModelStartupWorker>();

        var app = builder.Build();

        var gatewayHubContext = app.Services.GetRequiredService<IHubContext<GatewayHub, IGatewayHubClient>>();
        signalRLoggerProvider.SetHubContext(gatewayHubContext);

        var nativeLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("NativeStreamRedirector");
        InstantAIGate.Native.Logging.NativeStreamRedirector.Initialize(logMessage =>
        {
            LogNativeStderrMessage(nativeLogger, logMessage);
        });

        app.UseMiddleware<GatewayExceptionMiddleware>();
        app.UseMiddleware<ApiKeyAuthMiddleware>();
        app.UseAuthorization();
        app.UseBlazorFrameworkFiles();
        app.UseStaticFiles();

        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = _ => false
        });
        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = check => check.Name == "model_ready",
            ResultStatusCodes =
            {
                [HealthStatus.Healthy] = StatusCodes.Status200OK,
                [HealthStatus.Degraded] = StatusCodes.Status503ServiceUnavailable,
                [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable
            }
        });

        app.MapAttachmentEndpoints();
        app.MapHub<GatewayHub>("/hub/gateway");
        app.MapFallbackToFile("index.html");

        app.Run();
    }

    /// <summary>
    /// Classifies raw C++ stderr output so backend allocation faults (Vulkan/CUDA OOM, assertions,
    /// allocation errors) surface in operator logs and the dashboard terminal instead of being
    /// hidden below the default Info threshold.
    /// </summary>
    private static void LogNativeStderrMessage(ILogger logger, string logMessage)
    {
        if (string.IsNullOrWhiteSpace(logMessage))
        {
            return;
        }

        if (logMessage.Contains("error", StringComparison.OrdinalIgnoreCase)
            || logMessage.Contains("failed", StringComparison.OrdinalIgnoreCase)
            || logMessage.Contains("out of memory", StringComparison.OrdinalIgnoreCase)
            || logMessage.Contains("GGML_ASSERT", StringComparison.OrdinalIgnoreCase)
            || logMessage.Contains("VK_ERROR", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogError("{NativeMessage}", logMessage);
            return;
        }

        if (logMessage.Contains("warn", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("{NativeMessage}", logMessage);
            return;
        }

        logger.LogDebug("{NativeMessage}", logMessage);
    }
}