namespace InstantAIGate.Core.Tests.Server;

using Xunit;

/// <summary>
/// Shared xUnit collection ensuring a single WebApplicationFactory&lt;Program&gt; host
/// and a single native llama.cpp / Vulkan lifecycle across all server integration tests.
/// </summary>
[CollectionDefinition(Name)]
public sealed class GatewayServerCollection : ICollectionFixture<GatewayTestFixture>
{
    public const string Name = "GatewayServer";
}