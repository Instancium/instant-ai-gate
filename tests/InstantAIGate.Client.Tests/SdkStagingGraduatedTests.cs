namespace InstantAIGate.Client.Tests;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Attachments;
using InstantAIGate.Client.Chat;
using InstantAIGate.Client.Configuration;
using InstantAIGate.Client.Context;
using InstantAIGate.Client.DependencyInjection;
using InstantAIGate.Client.Telemetry;
using InstantAIGate.Client.Tests.Context;
using InstantAIGate.Client.Transport;
using InstantAIGate.Core.Dtos.Inference;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

public sealed class SdkStagingGraduatedTests
{
    [Fact]
    public async Task ScopedModelGatewayConnection_OverridesRepoIdsWithoutDisposingInnerConnection()
    {
        var inner = new StubGatewayConnection(new GatewayOptions
        {
            BaseUrl = "http://127.0.0.1:5000",
            ApiKey = "test-key",
            LlmRepoId = "base-llm",
            EmbeddingRepoId = "base-emb"
        });

        await using (var scoped = new ScopedModelGatewayConnection(inner, llmRepoId: "qwen-4b", embeddingRepoId: "bge-m3"))
        {
            Assert.Equal("qwen-4b", scoped.Options.LlmRepoId);
            Assert.Equal("bge-m3", scoped.Options.EmbeddingRepoId);
            Assert.Equal("base-llm", inner.Options.LlmRepoId);
            Assert.Equal("base-emb", inner.Options.EmbeddingRepoId);
        }

        Assert.False(inner.Disposed);
    }

    [Fact]
    public async Task GatewayConnectionPool_CreatesIsolatedConnectionsWithDistinctClientIdsAndRepoOverrides()
    {
        var baseOptions = Options.Create(new GatewayOptions
        {
            BaseUrl = "http://127.0.0.1:5000",
            ApiKey = "test-key",
            ClientId = "sdk-app"
        });

        var pool = new GatewayConnectionPool(baseOptions, NullLoggerFactory.Instance);

        await using IGatewayConnection c1 = pool.CreateIsolatedConnection(llmRepoId: "model-a", clientIdSuffix: "w1");
        await using IGatewayConnection c2 = pool.CreateIsolatedConnection(llmRepoId: "model-b", clientIdSuffix: "w2");

        Assert.NotSame(c1, c2);
        Assert.Equal("model-a", c1.Options.LlmRepoId);
        Assert.Equal("model-b", c2.Options.LlmRepoId);
        Assert.Equal("sdk-app-w1", c1.Options.ClientId);
        Assert.Equal("sdk-app-w2", c2.Options.ClientId);
    }

    [Fact]
    public async Task MeasuredStatelessChatContextStrategy_ReadsTokenCountBeforeDestroyingSession()
    {
        var fakeCommands = new FakeGatewaySessionCommands { TokenCount = 148 };
        var strategy = new MeasuredStatelessChatContextStrategy(_ => fakeCommands);
        var scope = new StubChatSessionScope("sess-measured", "qwen-4b");

        await strategy.PrepareTurnAsync(scope, TestContext.Current.CancellationToken);
        Assert.Equal(0, strategy.LastTurnTokens);

        await strategy.SealTurnAsync(scope, TestContext.Current.CancellationToken);

        Assert.Equal(148, strategy.LastTurnTokens);
        Assert.Equal(0, fakeCommands.TokenCount);
        Assert.Equal(
            ["Join:sess-measured:qwen-4b", "Count:sess-measured", "Destroy:sess-measured"],
            fakeCommands.Calls);
    }

    [Fact]
    public async Task MeasuredStatelessChatContextStrategy_StillDestroysSessionWhenTokenReadFails()
    {
        var fakeCommands = new FakeGatewaySessionCommands
        {
            TokenCount = 99,
            GetTokenCountError = new InvalidOperationException("transient read failure")
        };
        var strategy = new MeasuredStatelessChatContextStrategy(_ => fakeCommands);
        var scope = new StubChatSessionScope("sess-fault", "qwen-4b");

        await strategy.PrepareTurnAsync(scope, TestContext.Current.CancellationToken);
        await strategy.SealTurnAsync(scope, TestContext.Current.CancellationToken);

        Assert.Equal(0, strategy.LastTurnTokens);
        Assert.Equal(0, fakeCommands.TokenCount);
        Assert.Contains("Destroy:sess-fault", fakeCommands.Calls);
    }

    [Fact]
    public async Task PrefixWarmedSessionGuard_WarmsOnceAndRewarmsAfterReset()
    {
        var client = new RecordingChatClient();
        bool pinned = false;
        using var guard = new PrefixWarmedSessionGuard(
            client,
            isPrefixPinned: () => pinned,
            systemPrefix: new ChatMessage("system", "You are a precise assistant."));

        client.OnComplete = () => pinned = true;

        bool firstWarm = await guard.EnsurePrefixWarmedAsync(TestContext.Current.CancellationToken);
        bool secondWarm = await guard.EnsurePrefixWarmedAsync(TestContext.Current.CancellationToken);

        Assert.True(firstWarm);
        Assert.False(secondWarm);
        Assert.Single(client.CompletedMessages);

        // Simulate NukeAsync resetting PrefixEndPos back to null.
        pinned = false;
        bool thirdWarm = await guard.EnsurePrefixWarmedAsync(TestContext.Current.CancellationToken);

        Assert.True(thirdWarm);
        Assert.Equal(2, client.CompletedMessages.Count);
    }

    [Fact]
    public async Task AddInstantAIGateClient_RegistersPoolStatusWatcherAndAttachmentClient()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInstantAIGateClient(options =>
        {
            options.BaseUrl = "http://127.0.0.1:5000";
            options.ApiKey = "unit-test-key";
        });

        await using ServiceProvider provider = services.BuildServiceProvider(validateScopes: true);

        Assert.IsType<GatewayConnectionPool>(provider.GetRequiredService<IGatewayConnectionPool>());
        Assert.IsType<GatewayStatusWatcher>(provider.GetRequiredService<IGatewayStatusWatcher>());
        Assert.IsType<GatewayAttachmentClient>(provider.GetRequiredService<IGatewayAttachmentClient>());
        Assert.IsType<GatewayTelemetryClient>(provider.GetRequiredService<IGatewayTelemetryClient>());
    }

    private sealed class StubGatewayConnection(GatewayOptions options) : IGatewayConnection
    {
        public bool Disposed { get; private set; }
        public GatewayOptions Options { get; } = options;

        public Task<HubConnection> GetConnectedHubAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Unit test stub does not open live SignalR connections.");

        public Task EnsureReadyAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed record StubChatSessionScope(string SessionId, string RepoId) : IChatSessionScope
    {
        public HubConnection Hub => null!;
    }

    private sealed class RecordingChatClient : IChatClient
    {
        public string SessionId => "rec-session";
        public List<ChatMessage> CompletedMessages { get; } = [];
        public Action? OnComplete { get; set; }

        public Task<string> CompleteAsync(ChatMessage message, CancellationToken cancellationToken = default)
        {
            CompletedMessages.Add(message);
            OnComplete?.Invoke();
            return Task.FromResult("warmed");
        }

        public Task StreamAsync(ChatMessage message, Func<string, Task> onToken, CancellationToken cancellationToken = default) =>
            CompleteAsync(message, cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}