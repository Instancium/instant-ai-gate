namespace InstantAIGate.Core.Tests.Server;

using InstantAIGate.Core.Interfaces.Inference;
using InstantAIGate.Core.Tests.TestConfiguration;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Threading.Tasks;
using Xunit;

[Collection(GatewayServerCollection.Name)]
public class ModelStartupWorkerIntegrationTests
{
    private readonly GatewayTestFixture _fixture;
    private static readonly TestModelOptions ModelOptions = TestConfig.Model;

    public ModelStartupWorkerIntegrationTests(GatewayTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Host_Should_Be_Immediately_Responsive_On_Liveness_Probe()
    {
        var client = _fixture.CreatePublicClient();
        var response = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Worker_Should_Automatically_Load_Model_On_Startup()
    {
        Assert.True(_fixture.StartupModelLoadedOnBoot, "ModelStartupWorker did not reach 'Ready' state on host boot.");
        Assert.Equal(ModelOptions.RepoId, _fixture.StartupLoadedRepoId);

        await _fixture.EnsurePrimaryModelLoadedAsync();

        var modelManager = _fixture.Services.GetRequiredService<IModelManager>();
        var activeConfig = modelManager.GetModelSettings(ModelOptions.RepoId);
        Assert.NotNull(activeConfig);
        Assert.Equal(ModelOptions.RepoId, activeConfig.RepoId);
    }
}