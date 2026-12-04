namespace InstantAIGate.Client.Tests.Chat;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Chat;
using InstantAIGate.Client.Configuration;
using InstantAIGate.Client.Context;
using InstantAIGate.Core.Dtos.Inference;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Regression tests verifying that <see cref="ChatMapReduceClient"/> enforces
/// <see cref="ChatMapReduceRequest.MaxAggregatedChars"/> before dispatching the final turn.
/// WHY: when a commit log splits into 2 chunks (below the default ReduceGroupSize of 3),
/// bypassing tree-reduction pushes oversized unreduced summaries into the final prompt,
/// exhausting the model's ContextSize headroom and causing silent mid-sentence truncation.
/// </summary>
public sealed class ChatMapReduceClientBudgetTests
{
    [Fact]
    public async Task CompleteAsync_TwoOversizedMapSummariesExceedingMaxAggregatedChars_InvokesReduceBeforeFinal()
    {
        var ct = TestContext.Current.CancellationToken;
        var fakeClient = new ScriptedMapReduceChatClient();
        var factory = new SingleClientFactory(fakeClient);
        var mapReduce = new ChatMapReduceClient(factory, NullLogger<ChatMapReduceClient>.Instance);

        bool reduceInvoked = false;
        string? capturedFinalInput = null;
        var observedPhases = new List<MapReducePhase>();
        var progress = new InlineProgress<MapReduceProgress>(p => observedPhases.Add(p.Phase));

        // 2 map chunks, each producing 4,000 chars => 8,003 joined chars > MaxAggregatedChars (6,000),
        // mirroring the 2-part release pipeline run where ReduceGroupSize defaults to 3.
        fakeClient.EnqueueResponse("warmup-ack");
        fakeClient.EnqueueResponse(new string('A', 4_000));
        fakeClient.EnqueueResponse(new string('B', 4_000));
        fakeClient.EnqueueResponse(new string('R', 1_200)); // expected Reduce output
        fakeClient.EnqueueResponse("final-changelog");

        var request = new ChatMapReduceRequest
        {
            WarmupMessage = new ChatMessage("system", "shared prefix"),
            MapMessages =
            [
                new ChatMessage("user", "chunk-1"),
                new ChatMessage("user", "chunk-2")
            ],
            MaxAggregatedChars = 6_000,
            ReduceGroupSize = 3,
            ReducePromptFactory = groupText =>
            {
                reduceInvoked = true;
                return new ChatMessage("user", $"compress: {groupText}");
            },
            FinalPromptFactory = aggregated =>
            {
                capturedFinalInput = aggregated;
                return new ChatMessage("user", $"final: {aggregated}");
            },
            Progress = progress
        };

        string result = await mapReduce.CompleteAsync(request, ct);

        Assert.Equal("final-changelog", result);
        Assert.True(reduceInvoked, "Reduce phase was skipped even though joined map summaries exceeded MaxAggregatedChars.");
        Assert.Contains(MapReducePhase.Reduce, observedPhases);
        Assert.NotNull(capturedFinalInput);
        Assert.True(
            capturedFinalInput!.Length <= request.MaxAggregatedChars,
            $"Final prompt received {capturedFinalInput.Length} chars, exceeding MaxAggregatedChars ({request.MaxAggregatedChars}).");
    }

    private sealed class InlineProgress<T> : IProgress<T>
    {
        private readonly Action<T> _onReport;
        public InlineProgress(Action<T> onReport) => _onReport = onReport;
        public void Report(T value) => _onReport(value);
    }

    private sealed class SingleClientFactory : IChatClientFactory
    {
        private readonly IChatClient _client;
        public SingleClientFactory(IChatClient client) => _client = client;
        public IChatClient Create(ChatContextPolicy policy) => _client;
        public IChatClient Create(IChatContextStrategy strategy) => _client;
    }

    private sealed class ScriptedMapReduceChatClient : IChatClient
    {
        private readonly Queue<string> _responses = new();
        public string SessionId => "budget-test-session";

        public void EnqueueResponse(string text) => _responses.Enqueue(text);

        public Task<string> CompleteAsync(ChatMessage message, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_responses.Count > 0 ? _responses.Dequeue() : string.Empty);
        }

        public async Task StreamAsync(
            ChatMessage message,
            Func<string, Task> onToken,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string response = _responses.Count > 0 ? _responses.Dequeue() : string.Empty;
            if (!string.IsNullOrEmpty(response))
            {
                await onToken(response).ConfigureAwait(false);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task CompleteAsync_ReduceMakesNoLengthProgress_TerminatesWithoutInfiniteRecursion()
    {
        var ct = TestContext.Current.CancellationToken;
        var fakeClient = new ScriptedMapReduceChatClient();
        var mapReduce = new ChatMapReduceClient(
            new SingleClientFactory(fakeClient),
            NullLogger<ChatMapReduceClient>.Instance);

        fakeClient.EnqueueResponse("warmup-ack");
        fakeClient.EnqueueResponse(new string('A', 4_000));
        fakeClient.EnqueueResponse(new string('B', 4_000));
        fakeClient.EnqueueResponse(new string('R', 9_000)); // model failed to shrink below input size
        fakeClient.EnqueueResponse("final-changelog");

        var request = new ChatMapReduceRequest
        {
            WarmupMessage = new ChatMessage("system", "shared prefix"),
            MapMessages =
            [
                new ChatMessage("user", "chunk-1"),
            new ChatMessage("user", "chunk-2")
            ],
            MaxAggregatedChars = 6_000,
            ReduceGroupSize = 3,
            FinalPromptFactory = aggregated => new ChatMessage("user", $"final: {aggregated}")
        };

        string result = await mapReduce.CompleteAsync(request, ct);
        Assert.Equal("final-changelog", result);
    }
}