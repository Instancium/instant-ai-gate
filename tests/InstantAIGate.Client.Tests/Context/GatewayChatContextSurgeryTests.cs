namespace InstantAIGate.Client.Tests.Context;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Chat;
using InstantAIGate.Client.Context;
using InstantAIGate.Core.Dtos.Inference;

/// <summary>
/// Seam-based unit tests for context surgery (TZ C1, wave 1 scope per ADR-0001): verified physical
/// trimming on CPU profiles, ledger rebaselining so repeated trims stay addressable, loud refusal
/// under FlashAttention/GPU offload, verified destruction, and compaction over the existing
/// Map-Reduce pipeline with prefix re-warm.
/// </summary>
public sealed class GatewayChatContextSurgeryTests
{
    private const string SessionId = "surgery-session";

    private static async Task<(TokenLedgerChatContextStrategy Ledger, FakeGatewaySessionCommands Commands)> SeedAsync(
        int[] turnEnds,
        bool completeTranscript,
        CancellationToken ct)
    {
        var commands = new FakeGatewaySessionCommands();
        var ledger = new TokenLedgerChatContextStrategy(_ => commands);
        var observer = (IChatTurnObserver)ledger;
        var scope = new TestChatSessionScope(SessionId);

        for (int i = 0; i < turnEnds.Length; i++)
        {
            commands.TokenCount = turnEnds[i];
            observer.OnTurnStarting(new ChatMessage(i == 0 ? "system" : "user", $"message-{i}"));
            if (completeTranscript)
            {
                observer.OnTurnCompleted($"response-{i}");
            }

            await ledger.PrepareTurnAsync(scope, ct);
            await ledger.SealTurnAsync(scope, ct);
        }

        return (ledger, commands);
    }

    private static ChatContextSurgeryOptions CreateOptions() => new()
    {
        PrefixMessage = new ChatMessage("system", "prefix"),
        DistillPromptFactory = text => new ChatMessage("user", $"distill: {text}"),
        FinalPromptFactory = text => new ChatMessage("user", $"summarize: {text}")
    };

    [Fact]
    public async Task TrimAsync_CpuProfile_RemovesOlderTurnsAndPreservesPrefix()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ledger, commands) = await SeedAsync([40, 70, 100, 130], true, ct);
        var surgery = new GatewayChatContextSurgery(
            new FakeChatClient(), ledger, new FakeSurgeryConnection(), new FakeSurgeryTelemetry(), null, null, _ => commands);

        ContextSurgeryResult result = await surgery.TrimAsync(1, ct);

        Assert.Equal(130, result.TokensBefore);
        Assert.Equal(70, result.TokensAfter);
        Assert.Equal(2, result.TurnsRemoved);
        Assert.Equal(ContextSurgeryMechanism.Shift, result.Mechanism);
        Assert.Single(commands.Calls, c => c.StartsWith($"Shift:{SessionId}:40:60", StringComparison.Ordinal));
        Assert.Equal(40, ledger.PrefixEndPos);
        Assert.Equal(70, ledger.PastTokens);
        Assert.Single(ledger.TurnSpans);
        Assert.Equal(new SessionTurnTokenSpan(0, 40, 70), ledger.TurnSpans[0]);
    }

    [Fact]
    public async Task TrimAsync_RepeatedTrim_AddressesRetainedTurns()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ledger, commands) = await SeedAsync([40, 70, 100, 130], true, ct);
        var surgery = new GatewayChatContextSurgery(
            new FakeChatClient(), ledger, new FakeSurgeryConnection(), new FakeSurgeryTelemetry(), null, null, _ => commands);

        await surgery.TrimAsync(2, ct);
        ContextSurgeryResult second = await surgery.TrimAsync(1, ct);

        Assert.Equal(70, second.TokensAfter);
        Assert.Equal(1, second.TurnsRemoved);
        Assert.Equal(2, commands.Calls.Count(c => c.StartsWith("Shift:", StringComparison.Ordinal)));
        Assert.Equal(70, ledger.PastTokens);
    }

    [Fact]
    public async Task TrimAsync_FlashAttentionProfile_ThrowsNotSupportedWithoutMutating()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ledger, commands) = await SeedAsync([40, 70, 100], true, ct);
        var telemetry = new FakeSurgeryTelemetry();
        telemetry.Details = telemetry.Details with { FlashAttention = true };
        var surgery = new GatewayChatContextSurgery(
            new FakeChatClient(), ledger, new FakeSurgeryConnection(), telemetry, null, null, _ => commands);

        await Assert.ThrowsAsync<NotSupportedException>(() => surgery.TrimAsync(1, ct));
        Assert.DoesNotContain(commands.Calls, c => c.StartsWith("Shift:", StringComparison.Ordinal));
        Assert.Equal(100, ledger.PastTokens);
    }

    [Fact]
    public async Task TrimAsync_GpuOffloadProfile_ThrowsNotSupported()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ledger, commands) = await SeedAsync([40, 70, 100], true, ct);
        var telemetry = new FakeSurgeryTelemetry();
        telemetry.Details = telemetry.Details with { GpuLayers = 99 };
        var surgery = new GatewayChatContextSurgery(
            new FakeChatClient(), ledger, new FakeSurgeryConnection(), telemetry, null, null, _ => commands);

        await Assert.ThrowsAsync<NotSupportedException>(() => surgery.TrimAsync(1, ct));
    }

    [Fact]
    public async Task TrimAsync_NothingToRemove_PerformsNoMutation()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ledger, commands) = await SeedAsync([40, 70], true, ct);
        var surgery = new GatewayChatContextSurgery(
            new FakeChatClient(), ledger, new FakeSurgeryConnection(), new FakeSurgeryTelemetry(), null, null, _ => commands);

        ContextSurgeryResult result = await surgery.TrimAsync(5, ct);

        Assert.Equal(0, result.TurnsRemoved);
        Assert.Equal(result.TokensBefore, result.TokensAfter);
        Assert.DoesNotContain(commands.Calls, c => c.StartsWith("Shift:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TrimAsync_ServerCountDivergesFromLedger_ThrowsSessionLost()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ledger, commands) = await SeedAsync([40, 70, 100], true, ct);
        commands.TokenCount = 55;
        var surgery = new GatewayChatContextSurgery(
            new FakeChatClient(), ledger, new FakeSurgeryConnection(), new FakeSurgeryTelemetry(), null, null, _ => commands);

        await Assert.ThrowsAsync<GatewaySessionLostException>(() => surgery.TrimAsync(1, ct));
    }

    [Fact]
    public async Task TrimAsync_ShiftVerificationMismatch_ThrowsSessionLost()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ledger, commands) = await SeedAsync([40, 70, 100], true, ct);
        commands.ReduceOnShift = false;
        var surgery = new GatewayChatContextSurgery(
            new FakeChatClient(), ledger, new FakeSurgeryConnection(), new FakeSurgeryTelemetry(), null, null, _ => commands);

        await Assert.ThrowsAsync<GatewaySessionLostException>(() => surgery.TrimAsync(1, ct));
    }

    [Fact]
    public async Task NukeAsync_DestroysSessionVerifiesZeroAndClearsLedger()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ledger, commands) = await SeedAsync([40, 70, 100], true, ct);
        var surgery = new GatewayChatContextSurgery(
            new FakeChatClient(), ledger, new FakeSurgeryConnection(), new FakeSurgeryTelemetry(), null, null, _ => commands);

        ContextSurgeryResult result = await surgery.NukeAsync(ct);

        Assert.Equal(100, result.TokensBefore);
        Assert.Equal(0, result.TokensAfter);
        Assert.Equal(2, result.TurnsRemoved);
        Assert.Equal(ContextSurgeryMechanism.Destroy, result.Mechanism);
        Assert.Single(commands.Calls, c => c.StartsWith("Destroy:", StringComparison.Ordinal));
        Assert.Empty(ledger.TurnSpans);
        Assert.Null(ledger.PrefixEndPos);
        Assert.Equal(0, ledger.PastTokens);
    }

    [Fact]
    public async Task CompactAsync_WithoutPipeline_ThrowsInvalidOperation()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ledger, commands) = await SeedAsync([40, 70], true, ct);
        var surgery = new GatewayChatContextSurgery(
            new FakeChatClient(), ledger, new FakeSurgeryConnection(), new FakeSurgeryTelemetry(), null, null, _ => commands);

        await Assert.ThrowsAsync<InvalidOperationException>(() => surgery.CompactAsync(ct));
    }

    [Fact]
    public async Task CompactAsync_DistillsDestroysAndRewarmsPrefixThenSummary()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ledger, commands) = await SeedAsync([40, 70, 100], true, ct);
        var client = new FakeChatClient();
        var mapReduce = new FakeMapReduceClient();
        var surgery = new GatewayChatContextSurgery(
            client, ledger, new FakeSurgeryConnection(), new FakeSurgeryTelemetry(), mapReduce, CreateOptions(), _ => commands);

        ContextSurgeryResult result = await surgery.CompactAsync(ct);

        Assert.Equal(100, result.TokensBefore);
        Assert.Equal(2, result.TurnsRemoved);
        Assert.Equal(ContextSurgeryMechanism.Destroy, result.Mechanism);
        Assert.NotNull(mapReduce.LastRequest);
        Assert.Equal(2, mapReduce.LastRequest!.MapMessages.Count);
        Assert.Single(commands.Calls, c => c.StartsWith("Destroy:", StringComparison.Ordinal));
        Assert.Equal(2, client.Sent.Count);
        Assert.Equal("system", client.Sent[0].Role);
        Assert.Equal(mapReduce.Summary, client.Sent[1].Content);
    }

    [Fact]
    public async Task CompactAsync_IncompleteTranscript_ThrowsInvalidOperationWithoutMutating()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ledger, commands) = await SeedAsync([40, 70], false, ct);
        var surgery = new GatewayChatContextSurgery(
            new FakeChatClient(), ledger, new FakeSurgeryConnection(), new FakeSurgeryTelemetry(),
            new FakeMapReduceClient(), CreateOptions(), _ => commands);

        await Assert.ThrowsAsync<InvalidOperationException>(() => surgery.CompactAsync(ct));
        Assert.DoesNotContain(commands.Calls, c => c.StartsWith("Destroy:", StringComparison.Ordinal));
        Assert.Equal(70, ledger.PastTokens);
    }
}
