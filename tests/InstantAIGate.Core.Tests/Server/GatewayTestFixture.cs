namespace InstantAIGate.Core.Tests.Server;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Dtos.Status;
using InstantAIGate.Core.Interfaces.Inference;
using InstantAIGate.Core.Tests.TestConfiguration;
using InstantAIGate.Native.Bindings;
using InstantAIGate.Server;
using InstantAIGate.SSR.Contracts;
using InstantAIGate.SSR.Dtos;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using System.Globalization;
using InstantAIGate.Server.Configuration;

public class GatewayTestFixture : WebApplicationFactory<Program>, IAsyncLifetime
{
    public TestServerOptions ServerOptions { get; } = TestConfig.Server;
    public TestModelOptions ModelOptions { get; } = TestConfig.Model;

    public bool StartupModelLoadedOnBoot { get; private set; }
    public string? StartupLoadedRepoId { get; private set; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((context, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            { "InstantAIGate:AdminApiKey", ServerOptions.AdminApiKey },
            { "InstantAIGate:TenantApiKey", ServerOptions.TenantApiKey },
            { "InstantAIGate:StartupModel:Enabled", "true" },
            { "InstantAIGate:StartupModel:RepoId", ModelOptions.RepoId },
            { "InstantAIGate:StartupModel:RepoId:0", ModelOptions.RepoId },
            { "InstantAIGate:StartupModel:Profile", "Default" },
            // Isolate test host hardware profile from production Server/appsettings.json
            // so increasing production ContextSize cannot exhaust VRAM during test runs.
            { "InstantAIGate:HardwareProfiles:Default:ContextSize", ModelOptions.ModelLoad.ContextSize.ToString(CultureInfo.InvariantCulture) },
            { "InstantAIGate:HardwareProfiles:Default:BatchSize", ModelOptions.ModelLoad.BatchSize.ToString(CultureInfo.InvariantCulture) },
            { "InstantAIGate:HardwareProfiles:Default:GpuLayerCount", ModelOptions.ModelLoad.GpuLayerCount.ToString(CultureInfo.InvariantCulture) },
            { "InstantAIGate:HardwareProfiles:Default:Threads", ModelOptions.ModelLoad.Threads.ToString(CultureInfo.InvariantCulture) }
        });
        });

        builder.ConfigureServices(services =>
        {
            // Prevent production StartupModel:Models entries from loading extra models into VRAM.
            services.PostConfigure<StartupModelSettings>(settings => settings.Models.Clear());
            services.AddSingleton<IModelDownloader, TestModelDownloaderStub>();
            services.Configure<HubOptions>(options => options.EnableDetailedErrors = true);
        });
    }

    public async ValueTask InitializeAsync()
    {
        NativeLibraryLoader.Load();

        // Trigger host boot so ModelStartupWorker loads the primary test model once.
        _ = Server;

        var stateManager = Services.GetRequiredService<IGatewayStateManager>();
        var modelManager = Services.GetRequiredService<IModelManager>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!cts.Token.IsCancellationRequested)
        {
            var snapshot = stateManager.GetSnapshot();
            if (snapshot.Status == GatewayOperationalStatus.Ready)
            {
                StartupModelLoadedOnBoot = true;
                StartupLoadedRepoId = modelManager.GetActiveSettings()?.RepoId;
                return;
            }

            if (snapshot.Status == GatewayOperationalStatus.Faulted)
            {
                throw new InvalidOperationException(
                    $"GatewayTestFixture startup worker entered Faulted state: {snapshot.ErrorMessage}");
            }

            await Task.Delay(50, cts.Token);
        }

        throw new TimeoutException(
            "GatewayTestFixture: ModelStartupWorker did not reach 'Ready' state within 60 seconds.");
    }

    public async Task EnsurePrimaryModelLoadedAsync(CancellationToken ct = default)
    {
        var modelManager = Services.GetRequiredService<IModelManager>();
        var stateManager = Services.GetRequiredService<IGatewayStateManager>();

        if (modelManager.GetModelSettings(ModelOptions.RepoId) is null)
        {
            var loadOptions = ModelOptions.ModelLoad;
            var config = new ModelSettings
            {
                RepoId = ModelOptions.RepoId,
                ContextSize = loadOptions.ContextSize,
                GpuLayerCount = loadOptions.GpuLayerCount,
                BatchSize = loadOptions.BatchSize,
                Threads = loadOptions.Threads,
                VisionSupport = loadOptions.VisionSupport,
                Type = loadOptions.VisionSupport ? ModelType.Vlm : ModelType.Llm
            };

            await modelManager.LoadModelAsync(config, ct);
        }

        stateManager.SetReady(ModelOptions.RepoId);
    }

    public HttpClient CreatePublicClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri(ServerOptions.PublicBaseUrl)
    });

    public HttpClient CreateAdminClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri(ServerOptions.PublicBaseUrl)
    });

    public Uri GatewayHubUrl => new(new Uri(ServerOptions.PublicBaseUrl), "/hub/gateway");

    private sealed class TestModelDownloaderStub : IModelDownloader
    {
        public async Task DownloadModelAsync(
            string modelId,
            IReadOnlyList<string> downloadUrls,
            string destinationDirectory,
            IProgress<DownloadProgress> progress,
            CancellationToken ct = default)
        {
            progress.Report(new DownloadProgress(modelId, 50_000_000, 100_000_000, 25_000_000, 50.0f));
            await Task.Delay(50, ct);
            progress.Report(new DownloadProgress(modelId, 100_000_000, 100_000_000, 25_000_000, 100.0f));
        }

        public Task CancelDownloadAsync(string modelId) => Task.CompletedTask;
    }
}