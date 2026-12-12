# InstantAIGate.Client

Official .NET 10 client SDK for InstantAIGate. Provides a typed, capability-segregated SignalR + HTTP Claim-Check transport layer, reusable KV-cache context strategies, multi-model connection multiplexing, and verified context surgery over `/hub/gateway` and `/api/attachments`.

The governing goal: **no consumer should have to call the SignalR hub directly.** Anything that requires hand-written hub invocations, duplicated KV-cache verification, or ad-hoc binary attachment plumbing is treated as an SDK gap.

## Architectural Boundaries

`InstantAIGate.Client` is a thin, composable SDK. It owns transport and mechanics; consumers own domain policy.

### In Scope

- **Transport Plane** (`IGatewayConnection`, `IGatewayConnectionPool`, `ScopedModelGatewayConnection`):
  - `IGatewayConnection` — shared lazy `HubConnection` lifecycle, Bearer authentication, reconnect backoff, and push-fed readiness gating (`ReceiveGatewayStatus`).
  - `IGatewayConnectionPool` — creates dedicated, caller-owned `IGatewayConnection` instances for parallel stress/benchmark workloads.
  - `ScopedModelGatewayConnection` — non-owning decorator multiplexing distinct `LlmRepoId` / `EmbeddingRepoId` routes over an existing shared SignalR socket.
- **Claim-Check Binary Attachment Client** (`IGatewayAttachmentClient`): uploads raw binary payloads (`ReadOnlyMemory<byte>` or `Stream`) to RAM-only `POST /api/attachments` and returns lightweight `AttachmentRefContent` parts (with optional `InlineAttachmentThresholdBytes` fallback for tiny images).
- **Capability Clients** (interface segregation):
  - `IChatClient` — multimodal `ChatMessage` completion and token streaming with graceful server-side `CancelGeneration`.
  - `IChatMapReduceClient` — checkpointed Map-Reduce over a pinned warm prefix.
  - `IGatewayEmbeddingClient` — dense vectors, plus bounded-parallel batching via extensions.
  - `IGatewayTelemetryClient` & `IGatewayStatusWatcher` — read-only Data Plane inspection and unfiltered push status observation (`WatchStatusAsync`).
  - `IChatDiagnosticsClient` — per-turn `FinishReason` and post-turn cached token count.
  - `IGatewayDiagnosticsClient` — read-only Admin Plane hardware/session/queue telemetry (opt-in).
  - `IModelTransferClient` — per-model download progress as a push stream (opt-in).
- **Context Strategy Plane** (`IChatContextStrategy` + `PrefixWarmedSessionGuard`): `Stateless`, `MeasuredStateless`, `Conversational`, `Checkpointed`, and `TokenLedger` strategies mapped onto the gateway's lifecycle primitives, plus turn-0 prefix warmup guarding.
- **Context Surgery Mechanics** (`IChatContextSurgery`): `Trim` (`Shift` on CPU / `RollbackRedecode` on FlashAttention & GPU), `Compact`, and `Nuke` — hardware-aware KV-cache mutations with post-mutation verification.
- **Optional Companion Package (`InstantAIGate.Client.Imaging`):** SkiaSharp-backed multimodal image preparation and context-budget compression kept separate so `InstantAIGate.Client` remains free of native graphics dependencies.

### Strictly Out of Scope

- **Domain / product orchestration:** RAG pipelines, citation parsing, diff optimization, chat-history storage, prompt authoring. Surgery executes mechanics; it never decides what the conversation should say.
- **Third-party engine or graphics adapters:** no references to vector databases, SkiaSharp, or UI frameworks.
- **Control Plane mutations:** `LoadModel` / `SwapModel` / `UnloadModel` / `PurgeIdleContexts` / `SetQueueLimit` / `TriggerGarbageCollection` / `ForceKillSession` remain administrative operations outside this SDK. Only read-only admin observation is wrapped.

## Correctness Guarantees

- **True concurrent session multiplexing.** Operational errors arrive as session-addressed `GatewayErrorEnvelope` payloads carrying deterministic `GatewayErrorCode` values, so multiple `IChatClient` sessions safely share a single `IGatewayConnection` in parallel without cross-faulting.
- **Graceful server-side cancellation.** Cancelling a turn's `CancellationToken` dispatches a best-effort `CancelGeneration` RPC so the server halts native decoding immediately while preserving the session and its KV-cache.
- **Reconnect strictness.** Retained sessions are re-joined when the transport connection identity changes and verified against the last sealed baseline. A shortfall throws `GatewaySessionLostException` instead of silently continuing on an evicted cache.
- **Authoritative stream termination.** The end of a turn is a terminal push (`IsDone`, `ReceiveError`, `ReceiveContextOverflow`, `ReceiveSessionClosed`) or a connection lifecycle event — never the return of the prompt RPC. `GatewayOptions.StreamCompletionGracePeriod` bounds only a server that violates the streaming contract.
- **Verified mutations.** Every surgery operation reads the cached token count back from the gateway and fails loudly on divergence between the client ledger and the server KV-cache.

## Quick Start (Data Plane)

```csharp
services.AddInstantAIGateClient(options =>
{
    options.BaseUrl = "http://localhost:5000";
    options.ApiKey = Environment.GetEnvironmentVariable("Gateway__ApiKey")!;
    options.ClientId = "my-app";
});

await using IChatClient chat = chatClientFactory.Create(ChatContextPolicy.Conversational);
await foreach (string token in chat.StreamAsync("Explain KV-cache rollback.", ct))
{
    Console.Write(token);
}
```

## Claim-Check Multimodal Attachments (`IGatewayAttachmentClient`)

Upload binary files over HTTP (`POST /api/attachments`, strictly RAM-only on the server) and send lightweight `AttachmentRefContent` references through SignalR to avoid Base64 bloat and WebSocket Head-of-Line blocking:

```csharp
using InstantAIGate.Client.Attachments;
using InstantAIGate.Core.Dtos.Inference;

byte[] imageBytes = await File.ReadAllBytesAsync("diagram.png", ct);

ChatMessage message = await attachmentClient.PrepareMessageAsync(
    role: "user",
    text: "Describe this diagram.",
    attachments: [new BinaryAttachment(imageBytes, "image/png")],
    cancellationToken: ct);

string analysis = await chat.CompleteAsync(message, ct);
```

Payloads at or below `GatewayOptions.InlineAttachmentThresholdBytes` (default 16 KiB) may inline as `ImageBase64Content`; set `InlineAttachmentThresholdBytes = 0` to always stage over HTTP. For budget-aware image resizing prior to upload, install `InstantAIGate.Client.Imaging`.

## Model Multiplexing & Isolated Connection Pools

```csharp
// Multiplex another loaded model over the existing shared SignalR connection:
await using var scopedConnection = new ScopedModelGatewayConnection(sharedConnection, llmRepoId: "qwen3-vl-8b-instruct");

// Or open a dedicated connection for parallel benchmarks / isolation:
await using IGatewayConnection isolated = connectionPool.CreateIsolatedConnection(
    llmRepoId: "qwen3-4b-instruct",
    clientIdSuffix: "bench-1");
```

## Turn Diagnostics

`IChatClient` stays minimal; diagnostics are an opt-in capability check, not a breaking interface change.

```csharp
IChatDiagnosticsClient diagnostics = chat.AsDiagnostics();
ChatTurnResult turn = await diagnostics.CompleteDetailedAsync(new ChatMessage("user", "Summarize."), ct);
// turn.FinishReason distinguishes "stop", "length", "cancelled", or "repetition_loop".
// turn.PastTokens costs one additional GetSessionTokenCount read after the turn seals.
```

## Context Surgery & Turn-0 Prefix Warmup

Surgery requires a `TokenLedgerChatContextStrategy` the consumer owns, and `PrefixWarmedSessionGuard` guarantees that the system prefix is pinned as turn 0 (and automatically re-warmed after `NukeAsync`):

```csharp
var ledger = new TokenLedgerChatContextStrategy();
await using IChatClient chat = chatClientFactory.Create(ledger);
using var prefixGuard = new PrefixWarmedSessionGuard(
    chat,
    ledger,
    new ChatMessage("system", "You are a precise assistant."));

await prefixGuard.EnsurePrefixWarmedAsync(ct);
await chat.CompleteAsync("First question.", ct);

var surgery = new GatewayChatContextSurgery(chat, ledger, connection, telemetry);
ContextSurgeryResult trimmed = await surgery.TrimAsync(keepRecentTurns: 4, ct); // Shift (CPU) or RollbackRedecode (GPU/FA)
ContextSurgeryResult cleared = await surgery.NukeAsync(ct);
```

`CompactAsync` additionally takes `IChatMapReduceClient` and caller-supplied prompt factories:

```csharp
var surgery = new GatewayChatContextSurgery(chat, ledger, connection, telemetry, mapReduce,
    new ChatContextSurgeryOptions
    {
        PrefixMessage = new ChatMessage("system", "You are a precise assistant."),
        DistillPromptFactory = text => new ChatMessage("user", $"Condense:\n{text}"),
        FinalPromptFactory = notes => new ChatMessage("user", $"Merge into one summary:\n{notes}")
    });

ContextSurgeryResult compacted = await surgery.CompactAsync(ct);
```

## Push Gateway Status Observation

```csharp
await foreach (GatewayStatusDetails status in telemetryClient.WatchStatusAsync(ct))
{
    Console.WriteLine($"{status.Status} ({status.ActiveModelId})");
}
```

## Bounded-Parallel Embeddings

```csharp
IReadOnlyList<EmbeddingResponse> vectors = await embeddingClient.EmbedBatchParallelAsync(
    chunks,
    new EmbeddingBatchOptions(MaxConcurrency: 4) { MaxRetryAttempts = 3 },
    progress,
    ct);
```

Results keep input order. Queue-capacity rejections are retried with exponential backoff instead of failing the batch.

## Opt-in Admin Telemetry

```csharp
services.AddInstantAIGateDiagnostics(options =>
{
    options.BaseUrl = "http://localhost:5000";
    options.AdminHubPath = "/hub/gateway";   // supplied from server configuration, no invented default
    options.ApiKey = Environment.GetEnvironmentVariable("Gateway__AdminApiKey")!;
});

await foreach (DashboardTelemetrySnapshot snapshot in diagnosticsClient.WatchDashboardAsync(ct))
{
    Console.WriteLine($"{snapshot.Hardware.VramUsedBytes} / {snapshot.Hardware.VramTotalBytes}");
}
```

## Opt-in Download Progress

```csharp
services.AddInstantAIGateModelTransfer();   // reuses the Data Plane connection

await foreach (GatewayStatusDetails status in transferClient.WatchDownloadAsync("qwen3-4b-instruct", ct))
{
    Console.WriteLine($"{status.ProgressPercentage:F1}% ({status.BytesPerSecond / 1048576:F1} MB/s)");
}
```

## Evolution & Contribution Rules

- **Extend via strategies and extensions, not parameters.** New KV-cache behaviors implement `IChatContextStrategy`; new capabilities arrive as interfaces, DTOs, extensions, and opt-in DI.
- **Zero consumer leakage.** Never hardcode consumer names in session IDs or messages; use `GatewayOptions.ClientId`.
- **No magic strings.** Hub method names resolve through `nameof` on `IGatewayHub` (`GatewayHubMethods`) or `IGatewayHubAdmin` (`GatewayAdminHubMethods`).
- **No hardcoded limits.** Paths, keys, concurrency, grace periods, thresholds, and retry policies come from options with `Validate()`.
- **Synchronized releases.** `InstantAIGate.Core`, `InstantAIGate.Client`, and `InstantAIGate.Client.Imaging` are versioned and packed together.
- **XML documentation.** All public types and members carry `///` docs explaining why the contract exists. Builds treat warnings as errors.

## License

Licensed under the Apache License 2.0. See `LICENSE.txt` for details.