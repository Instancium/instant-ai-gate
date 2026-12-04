namespace InstantAIGate.Core.Tests.Inference;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Exceptions;
using InstantAIGate.Core.Interfaces.Inference;
using InstantAIGate.Core.Tests.Server;
using InstantAIGate.Core.Tests.TestConfiguration;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Threading.Tasks;
using Xunit;

[Collection(GatewayServerCollection.Name)]
public class LlamaInferenceProtectionTests
{
    private readonly GatewayTestFixture _fixture;

    public LlamaInferenceProtectionTests(GatewayTestFixture fixture)
    {
        _fixture = fixture;
        InstantAIGate.Native.Bindings.NativeLibraryLoader.Load();
    }

    [Fact]
    public async Task StreamDeltaGenerationAsync_WhenExceedingContextSize_ThrowsContextOverflowException_WithoutDecoding()
    {
        var sessionManager = _fixture.Services.GetRequiredService<ISessionInferenceManager>();
        var inferenceEngine = _fixture.Services.GetRequiredService<IInferenceEngine>();
        var modelManager = _fixture.Services.GetRequiredService<IModelManager>();
        string repoId = TestConfig.Model.RepoId;
        string sessionId = $"overflow-test-{Guid.NewGuid():N}";
        var activeConfig = modelManager.GetActiveSettings();
        if (activeConfig == null || activeConfig.RepoId != repoId)
        {
            var loadOptions = TestConfig.Model.ModelLoad;
            var config = new ModelSettings
            {
                RepoId = repoId,
                ContextSize = loadOptions.ContextSize,
                GpuLayerCount = loadOptions.GpuLayerCount,
                BatchSize = loadOptions.BatchSize,
                Threads = loadOptions.Threads,
                VisionSupport = loadOptions.VisionSupport,
                Type = loadOptions.VisionSupport ? ModelType.Vlm : ModelType.Llm
            };
            await modelManager.LoadModelAsync(config);
            activeConfig = modelManager.GetActiveSettings();
        }

        await sessionManager.CreateSessionAsync(new SessionStartRequest(sessionId, repoId));
        try
        {
            int contextLimit = activeConfig!.ContextSize;
            sessionManager.UpdatePastTokensCount(sessionId, contextLimit - 10);
            var deltaMessage = new ChatMessage(
                "user",
                "This is a long test prompt that will definitively exceed the remaining context limit and trigger the Fail-Safe Guard.");
            var enumerator = inferenceEngine.StreamDeltaGenerationAsync(sessionId, deltaMessage);
            var act = async () =>
            {
                await foreach (var _ in enumerator) { }
            };
            var ex = await Assert.ThrowsAsync<ContextOverflowException>(act);
            Assert.Equal(sessionId, ex.SessionId);
        }
        finally
        {
            await sessionManager.ReleaseSessionAsync(sessionId);
        }
    }

    [Fact]
    public async Task StreamDeltaEventsAsync_WhenGenerationHitsTokenLimitBeforeEog_ReportsLengthFinishReason()
    {
        var sessionManager = _fixture.Services.GetRequiredService<ISessionInferenceManager>();
        var inferenceEngine = _fixture.Services.GetRequiredService<IInferenceEngine>();
        var detailedEngine = Assert.IsAssignableFrom<IDetailedInferenceEngine>(inferenceEngine);
        await _fixture.EnsurePrimaryModelLoadedAsync();
        string repoId = TestConfig.Model.RepoId;
        string sessionId = $"length-reason-test-{Guid.NewGuid():N}";
        await sessionManager.CreateSessionAsync(new SessionStartRequest(sessionId, repoId));
        try
        {
            var prompt = new ChatMessage(
                "user",
                "Write a numbered list from 1 to 200 where each item is a complete sentence explaining software testing.");
            var tightSettings = new InferenceSettings
            {
                MaxTokens = 16,
                Temperature = 0.1f,
                Seed = 42
            };
            SessionTokenDelta? terminalDelta = null;
            int contentChunks = 0;
            await foreach (var delta in detailedEngine.StreamDeltaEventsAsync(sessionId, prompt, tightSettings))
            {
                if (!string.IsNullOrEmpty(delta.Content))
                {
                    contentChunks++;
                }

                if (delta.IsDone)
                {
                    terminalDelta = delta;
                }
            }

            Assert.True(contentChunks > 0, "Model must produce content before reaching the token limit.");
            Assert.NotNull(terminalDelta);
            Assert.Equal("length", terminalDelta!.FinishReason);
        }
        finally
        {
            await sessionManager.ReleaseSessionAsync(sessionId);
        }
    }

    [Fact]
    public async Task DecodeMessagesAsync_AfterRollbackToPosition_PrefillsRetainedTurnAndAllowsSubsequentGeneration()
    {
        var sessionManager = _fixture.Services.GetRequiredService<ISessionInferenceManager>();
        var inferenceEngine = _fixture.Services.GetRequiredService<IInferenceEngine>();
        var detailedEngine = Assert.IsAssignableFrom<IDetailedInferenceEngine>(inferenceEngine);
        await _fixture.EnsurePrimaryModelLoadedAsync();

        string repoId = TestConfig.Model.RepoId;
        string sessionId = $"redecode-test-{Guid.NewGuid():N}";
        await sessionManager.CreateSessionAsync(new SessionStartRequest(sessionId, repoId));
        try
        {
            var shortSettings = new InferenceSettings
            {
                MaxTokens = 8,
                Temperature = 0.1f,
                Seed = 42
            };

            await foreach (var _ in detailedEngine.StreamDeltaEventsAsync(
                sessionId,
                new ChatMessage("system", "You are a concise assistant."),
                shortSettings))
            {
            }

            int prefixEnd = sessionManager.GetPastTokensCount(sessionId);
            Assert.True(prefixEnd > 0, "System prefix must populate KV-cache.");

            await foreach (var _ in detailedEngine.StreamDeltaEventsAsync(
                sessionId,
                new ChatMessage("user", "Say alpha."),
                shortSettings))
            {
            }

            int afterEvictableTurn = sessionManager.GetPastTokensCount(sessionId);
            Assert.True(afterEvictableTurn > prefixEnd);

            await sessionManager.RollbackToPositionAsync(sessionId, prefixEnd);
            Assert.Equal(prefixEnd, sessionManager.GetPastTokensCount(sessionId));

            await inferenceEngine.DecodeMessagesAsync(
                sessionId,
                [
                    new ChatMessage("user", "The code word is ORION."),
                    new ChatMessage("assistant", "Acknowledged. The code word is ORION.")
                ]);

            int afterRedecode = sessionManager.GetPastTokensCount(sessionId);
            Assert.True(afterRedecode > prefixEnd, "DecodeMessagesAsync must advance PastTokens strictly beyond prefixEnd.");

            SessionTokenDelta? terminalDelta = null;
            await foreach (var delta in detailedEngine.StreamDeltaEventsAsync(
                sessionId,
                new ChatMessage("user", "Confirm with one word: Ready."),
                shortSettings))
            {
                if (delta.IsDone)
                {
                    terminalDelta = delta;
                }
            }

            Assert.NotNull(terminalDelta);
            Assert.True(sessionManager.GetPastTokensCount(sessionId) > afterRedecode);
        }
        finally
        {
            await sessionManager.ReleaseSessionAsync(sessionId);
        }
    }
}
