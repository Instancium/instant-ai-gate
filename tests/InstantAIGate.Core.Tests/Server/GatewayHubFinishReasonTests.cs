namespace InstantAIGate.Core.Tests.Server;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Interfaces.Inference;
using InstantAIGate.Core.Interfaces.Infrastructure;
using InstantAIGate.Server.Configuration;
using InstantAIGate.Server.Hubs;
using InstantAIGate.Server.Services.Workers;
using InstantAIGate.SSR.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Xunit;

/// <summary>
/// Regression tests proving <see cref="GatewayHub.SendPromptDelta"/> propagates the terminal
/// <see cref="SessionTokenDelta.FinishReason"/> reported by <see cref="IDetailedInferenceEngine"/>
/// instead of masking context/token truncation as a normal "stop".
/// </summary>
public sealed class GatewayHubFinishReasonTests
{
    [Theory]
    [InlineData("length")]
    [InlineData("repetition_loop")]
    [InlineData("stop")]
    public async Task SendPromptDelta_DetailedEngineEmitsTerminalReason_PropagatesExactFinishReason(string expectedReason)
    {
        const string sessionId = "finish-reason-session";
        var received = new List<SessionTokenDelta>();

        var mockEngine = new Mock<IInferenceEngine>();
        mockEngine.As<IDetailedInferenceEngine>()
            .Setup(e => e.StreamDeltaEventsAsync(sessionId, It.IsAny<ChatMessage>(), null, It.IsAny<CancellationToken>()))
            .Returns(EmitDeltasAsync(sessionId, expectedReason));

        var hub = CreateHub(mockEngine.Object, received);

        await hub.SendPromptDelta(sessionId, new ChatMessage("user", "generate release notes"));

        Assert.Equal(2, received.Count);
        Assert.Equal("partial output", received[0].Content);
        Assert.False(received[0].IsDone);
        Assert.True(received[1].IsDone);
        Assert.Equal(expectedReason, received[1].FinishReason);
    }

    private static async IAsyncEnumerable<SessionTokenDelta> EmitDeltasAsync(
        string sessionId,
        string finishReason,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return new SessionTokenDelta(sessionId, "partial output");
        yield return new SessionTokenDelta(sessionId, string.Empty, IsDone: true, FinishReason: finishReason);
        await Task.CompletedTask;
    }

    private static GatewayHub CreateHub(IInferenceEngine engine, List<SessionTokenDelta> sink)
    {
        var config = new ConfigurationBuilder().Build();
        var storage = Options.Create(new StorageSettings { ModelsDirectory = Path.GetTempPath() });
        var downloadChannel = Channel.CreateUnbounded<DownloadJob>();
        var profilePolicy = new HardwareProfilePolicy(config, NullLogger<HardwareProfilePolicy>.Instance);

        var hub = new GatewayHub(
            new Mock<ISessionInferenceManager>().Object,
            engine,
            new Mock<IModelManager>().Object,
            new Mock<IModelCatalogService>().Object,
            new Mock<IQueueManager>().Object,
            config,
            storage,
            downloadChannel.Writer,
            new Mock<IGatewayStateManager>().Object,
            new Mock<IHardwareTelemetryProvider>().Object,
            new Mock<IEmbeddingModelResolver>().Object,
            profilePolicy,
            NullLogger<GatewayHub>.Instance);

        var mockCaller = new Mock<IGatewayHubClient>();
        mockCaller
            .Setup(c => c.ReceiveTokenDelta(It.IsAny<SessionTokenDelta>()))
            .Callback<SessionTokenDelta>(sink.Add)
            .Returns(Task.CompletedTask);

        var mockClients = new Mock<IHubCallerClients<IGatewayHubClient>>();
        mockClients.SetupGet(c => c.Caller).Returns(mockCaller.Object);

        var mockContext = new Mock<HubCallerContext>();
        mockContext.SetupGet(c => c.ConnectionId).Returns("test-conn");
        mockContext.SetupGet(c => c.ConnectionAborted).Returns(CancellationToken.None);

        hub.Clients = mockClients.Object;
        hub.Context = mockContext.Object;
        return hub;
    }
}