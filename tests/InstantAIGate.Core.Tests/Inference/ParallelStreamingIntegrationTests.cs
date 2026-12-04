namespace InstantAIGate.Core.Tests.Inference;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Dtos.Status;
using InstantAIGate.Core.Interfaces.Inference;
using InstantAIGate.Core.Tests.Server;
using InstantAIGate.Core.Tests.TestConfiguration;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

/// <summary>
/// Native-level parallelism proof and throughput measurement for concurrent sessions.
/// WHY TWO SIGNALS: "both sessions Generating" alone only proves the execution gates overlap —
/// a hypothetical global lock inside the engine would still hold both gates. The authoritative
/// structural signal is the overlap of content-token intervals: under serialized decoding the
/// first token of session B strictly follows the last token of session A, so the intervals can
/// never intersect. Timeouts here are deadlock detectors, not speed heuristics; wall-clock
/// speedup is REPORTED for human interpretation and deliberately never asserted.
/// <para>
/// WHY TASK.RUN PER TURN: the inference engine is an async iterator whose awaits all complete
/// synchronously when resources are free (per-session gate, pooled context, model lease), while
/// llama_decode is a blocking native call. Started from a single thread, the first turn runs to
/// completion on that thread before the second even begins — a test-harness serialization that
/// does NOT exist on the real server, where SignalR dispatches each hub invocation on its own
/// thread-pool thread. Task.Run reproduces that dispatch faithfully; removing it re-introduces
/// the false "serialized" verdict.
/// </para>
/// </summary>
[Collection(GatewayServerCollection.Name)]
public sealed class ParallelStreamingIntegrationTests
{
    private const int GenerationTokens = 192;
    private static readonly TimeSpan DeadlockGuard = TimeSpan.FromSeconds(120);

    private readonly GatewayTestFixture _fixture;
    private readonly ITestOutputHelper _output;

    public ParallelStreamingIntegrationTests(GatewayTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
        InstantAIGate.Native.Bindings.NativeLibraryLoader.Load();
    }

    private static InferenceSettings LongGeneration => new()
    {
        MaxTokens = GenerationTokens,
        Temperature = 0.1f,
        Seed = 42
    };

    private static ChatMessage LongPrompt => new(
        "user",
        "Write a numbered list from 1 to 200 where each item is a complete sentence explaining software testing.");

    [Fact]
    public async Task StreamDeltaEventsAsync_TwoSessions_DecodeConcurrently()
    {
        await _fixture.EnsurePrimaryModelLoadedAsync();
        using var deadlockCts = new CancellationTokenSource(DeadlockGuard);
        CancellationToken ct = deadlockCts.Token;
        var sessionManager = _fixture.Services.GetRequiredService<ISessionInferenceManager>();
        string repoId = TestConfig.Model.RepoId;
        string sessionA = $"parallel-a-{Guid.NewGuid():N}";
        string sessionB = $"parallel-b-{Guid.NewGuid():N}";

        await sessionManager.CreateSessionAsync(new SessionStartRequest(sessionA, repoId), ct);
        await sessionManager.CreateSessionAsync(new SessionStartRequest(sessionB, repoId), ct);
        try
        {
            // Each turn on its own thread, mirroring SignalR hub-invocation dispatch.
            Task<TurnMeasurement> turnA = Task.Run(() => RunTurnAsync(sessionA, ct), ct);
            Task<TurnMeasurement> turnB = Task.Run(() => RunTurnAsync(sessionB, ct), ct);
            bool gatesOverlapped = await ObserveConcurrentGenerationAsync(sessionA, sessionB, turnA, turnB, ct);

            TurnMeasurement a = await turnA;
            TurnMeasurement b = await turnB;

            Assert.True(gatesOverlapped,
                "Sessions were never observed in Generating state simultaneously — execution is serialized " +
                "at the session-gate or context-lease level (check SessionInferenceManager / ModelManager).");
            Assert.True(a.ContentChunks > 0 && b.ContentChunks > 0, "Both sessions must produce content.");
            Assert.NotNull(a.FinishReason);
            Assert.NotNull(b.FinishReason);

            TimeSpan overlap = ComputeTokenIntervalOverlap(a, b);
            Assert.True(overlap > TimeSpan.Zero,
                "Content-token intervals are disjoint — native decoding is serialized even though gates overlap " +
                "(check for a global lock inside the inference engine or a shared native context).");

            _output.WriteLine($"Structural proof OK: token-interval overlap = {overlap.TotalMilliseconds:F0} ms.");
        }
        finally
        {
            await sessionManager.ReleaseSessionAsync(sessionA, destroySlot: true, CancellationToken.None);
            await sessionManager.ReleaseSessionAsync(sessionB, destroySlot: true, CancellationToken.None);
        }
    }

    [Fact]
    public async Task ParallelStreaming_TwoSessions_MeasuresOverlapAndThroughput()
    {
        await _fixture.EnsurePrimaryModelLoadedAsync();
        using var deadlockCts = new CancellationTokenSource(DeadlockGuard);
        CancellationToken ct = deadlockCts.Token;
        var sessionManager = _fixture.Services.GetRequiredService<ISessionInferenceManager>();
        var modelManager = _fixture.Services.GetRequiredService<IModelManager>();
        string repoId = TestConfig.Model.RepoId;

        // ---- Phase 1: sequential baseline (deliberately on one thread, one after another) ----
        string seq1 = $"measure-seq1-{Guid.NewGuid():N}";
        string seq2 = $"measure-seq2-{Guid.NewGuid():N}";
        TurnMeasurement s1, s2;
        var sequentialWall = Stopwatch.StartNew();
        try
        {
            await sessionManager.CreateSessionAsync(new SessionStartRequest(seq1, repoId), ct);
            await sessionManager.CreateSessionAsync(new SessionStartRequest(seq2, repoId), ct);
            s1 = await RunTurnAsync(seq1, ct);
            s2 = await RunTurnAsync(seq2, ct);
        }
        finally
        {
            await sessionManager.ReleaseSessionAsync(seq1, destroySlot: true, CancellationToken.None);
            await sessionManager.ReleaseSessionAsync(seq2, destroySlot: true, CancellationToken.None);
        }
        sequentialWall.Stop();

        // ---- Phase 2: parallel execution on two fresh sessions, each on its own thread ----
        string par1 = $"measure-par1-{Guid.NewGuid():N}";
        string par2 = $"measure-par2-{Guid.NewGuid():N}";
        TurnMeasurement p1, p2;
        bool gatesOverlapped;
        var parallelWall = Stopwatch.StartNew();
        try
        {
            await sessionManager.CreateSessionAsync(new SessionStartRequest(par1, repoId), ct);
            await sessionManager.CreateSessionAsync(new SessionStartRequest(par2, repoId), ct);
            Task<TurnMeasurement> turn1 = Task.Run(() => RunTurnAsync(par1, ct), ct);
            Task<TurnMeasurement> turn2 = Task.Run(() => RunTurnAsync(par2, ct), ct);
            gatesOverlapped = await ObserveConcurrentGenerationAsync(par1, par2, turn1, turn2, ct);
            p1 = await turn1;
            p2 = await turn2;
        }
        finally
        {
            await sessionManager.ReleaseSessionAsync(par1, destroySlot: true, CancellationToken.None);
            await sessionManager.ReleaseSessionAsync(par2, destroySlot: true, CancellationToken.None);
        }
        parallelWall.Stop();

        // ---- Structural assertions (deterministic, machine-independent) ----
        Assert.True(gatesOverlapped, "Parallel phase never observed both sessions Generating — serialized.");
        TimeSpan overlap = ComputeTokenIntervalOverlap(p1, p2);
        Assert.True(overlap > TimeSpan.Zero, "Parallel phase token intervals are disjoint — serialized decode.");
        Assert.True(s1.ContentChunks > 0 && s2.ContentChunks > 0 && p1.ContentChunks > 0 && p2.ContentChunks > 0);

        // ---- Measurement report (never asserted: wall-clock numbers are for humans) ----
        double speedup = sequentialWall.Elapsed.TotalMilliseconds /
                         Math.Max(1.0, parallelWall.Elapsed.TotalMilliseconds);
        double seqRate = (s1.ContentChunks + s2.ContentChunks) / Math.Max(0.001, sequentialWall.Elapsed.TotalSeconds);
        double parRate = (p1.ContentChunks + p2.ContentChunks) / Math.Max(0.001, parallelWall.Elapsed.TotalSeconds);
        double overlapPercent = 100.0 * overlap.TotalMilliseconds /
            Math.Max(1.0, Math.Min(p1.Wall.TotalMilliseconds, p2.Wall.TotalMilliseconds));

        var pool = modelManager.GetModelsPoolTelemetry()
            .FirstOrDefault(m => string.Equals(m.RepoId, repoId, StringComparison.OrdinalIgnoreCase));

        _output.WriteLine($"=== Parallel streaming measurement: {repoId} ===");
        if (pool is not null)
        {
            _output.WriteLine($"Profile: GpuLayers={pool.GpuLayers}, MaxContexts={pool.MaxContexts}, " +
                              $"ContextSize={pool.ContextSize}, KV={pool.KvCacheQuantization}");
        }
        _output.WriteLine($"Settings: MaxTokens={GenerationTokens}, Temperature=0.1, Seed=42 (identical turns)");
        _output.WriteLine("");
        _output.WriteLine("Phase        Turn   Wall(ms)   TTFT(ms)   Chunks   Chars   PromptTPS   EvalTPS");
        WriteRow("sequential", "s1", s1);
        WriteRow("sequential", "s2", s2);
        WriteRow("parallel", "p1", p1);
        WriteRow("parallel", "p2", p2);
        _output.WriteLine("");
        _output.WriteLine($"Sequential total wall : {sequentialWall.Elapsed.TotalMilliseconds:F0} ms");
        _output.WriteLine($"Parallel total wall   : {parallelWall.Elapsed.TotalMilliseconds:F0} ms");
        _output.WriteLine($"Token-interval overlap: {overlap.TotalMilliseconds:F0} ms ({overlapPercent:F0}% of shorter turn)");
        _output.WriteLine($"Wall-clock speedup    : {speedup:F2}x");
        _output.WriteLine($"Aggregate chunk rate  : {seqRate:F1}/s sequential -> {parRate:F1}/s parallel");
        _output.WriteLine($"Native EvalTPS sum    : {s1.EvalTps + s2.EvalTps:F1} sequential vs {p1.EvalTps + p2.EvalTps:F1} parallel");
        _output.WriteLine("");
        _output.WriteLine("Interpretation: ~1.0x with zero overlap = serialization (blocker);");
        _output.WriteLine("1.2-1.8x = real parallelism with GPU/CPU contention (architecture A, expected);");
        _output.WriteLine("~2.0x = near-ideal overlap. Aggregate TPS scaling beyond that requires");
        _output.WriteLine("batched multi-seq decoding (architecture B / continuous batching).");
    }

    private async Task<TurnMeasurement> RunTurnAsync(string sessionId, CancellationToken ct)
    {
        var engine = Assert.IsAssignableFrom<IDetailedInferenceEngine>(
            _fixture.Services.GetRequiredService<IInferenceEngine>());
        var sessionManager = _fixture.Services.GetRequiredService<ISessionInferenceManager>();

        var startedAt = DateTimeOffset.UtcNow;
        var wall = Stopwatch.StartNew();
        DateTimeOffset firstTokenAt = default;
        DateTimeOffset lastTokenAt = default;
        int chunks = 0;
        int chars = 0;
        string? finishReason = null;

        await foreach (SessionTokenDelta delta in engine.StreamDeltaEventsAsync(
            sessionId, LongPrompt, LongGeneration, ct))
        {
            if (!string.IsNullOrEmpty(delta.Content))
            {
                if (chunks == 0)
                {
                    firstTokenAt = DateTimeOffset.UtcNow;
                }
                lastTokenAt = DateTimeOffset.UtcNow;
                chunks++;
                chars += delta.Content.Length;
            }
            if (delta.IsDone)
            {
                finishReason = delta.FinishReason;
            }
        }
        wall.Stop();

        var telemetry = sessionManager.GetSessionsTelemetry().Single(s => s.SessionId == sessionId);
        TimeSpan ttft = firstTokenAt == default ? TimeSpan.Zero : firstTokenAt - startedAt;
        return new TurnMeasurement(
            sessionId, chunks, chars, finishReason, wall.Elapsed, ttft,
            firstTokenAt, lastTokenAt, telemetry.PromptTps, telemetry.EvalTps);
    }

    private async Task<bool> ObserveConcurrentGenerationAsync(
        string sessionA, string sessionB, Task turnA, Task turnB, CancellationToken ct)
    {
        var sessionManager = _fixture.Services.GetRequiredService<ISessionInferenceManager>();
        while (!turnA.IsCompleted || !turnB.IsCompleted)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = sessionManager.GetSessionsTelemetry();
            bool aGenerating = snapshot.Any(s => s.SessionId == sessionA && s.State == SessionStateType.Generating);
            bool bGenerating = snapshot.Any(s => s.SessionId == sessionB && s.State == SessionStateType.Generating);
            if (aGenerating && bGenerating)
            {
                return true;
            }
            await Task.Delay(5, ct);
        }
        return false;
    }

    private static TimeSpan ComputeTokenIntervalOverlap(TurnMeasurement a, TurnMeasurement b)
    {
        if (a.FirstTokenAt == default || b.FirstTokenAt == default)
        {
            return TimeSpan.Zero;
        }
        DateTimeOffset start = a.FirstTokenAt > b.FirstTokenAt ? a.FirstTokenAt : b.FirstTokenAt;
        DateTimeOffset end = a.LastTokenAt < b.LastTokenAt ? a.LastTokenAt : b.LastTokenAt;
        TimeSpan overlap = end - start;
        return overlap > TimeSpan.Zero ? overlap : TimeSpan.Zero;
    }

    private void WriteRow(string phase, string label, TurnMeasurement m) =>
        _output.WriteLine(
            $"{phase,-12} {label,-6} {m.Wall.TotalMilliseconds,8:F0} {m.Ttft.TotalMilliseconds,10:F0} " +
            $"{m.ContentChunks,8} {m.ContentChars,7} {m.PromptTps,11:F1} {m.EvalTps,9:F1}");

    private sealed record TurnMeasurement(
        string SessionId,
        int ContentChunks,
        int ContentChars,
        string? FinishReason,
        TimeSpan Wall,
        TimeSpan Ttft,
        DateTimeOffset FirstTokenAt,
        DateTimeOffset LastTokenAt,
        double PromptTps,
        double EvalTps);
}