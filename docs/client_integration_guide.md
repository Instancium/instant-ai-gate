# InstantAIGate — Client Integration Guide

Version: 1.8.0 (Multi-Model Runtime, Official .NET SDK, Verified Context Mechanics)

Target audience: backend and frontend developers integrating client applications with the
InstantAIGate Gateway through the official .NET SDK (`InstantAIGate.Client`) or raw SignalR clients.

This document covers the architecture, the official .NET SDK, the raw SignalR wire protocol, data
contracts, payload limits, error handling, and the server configuration parameters that affect
client integrations.

## Table of Contents

1. [Choosing an Integration Path](#1-choosing-an-integration-path)
2. [Official .NET SDK](#2-official-net-sdk-instantaigateclient)
3. [Multi-Model Client Architecture](#3-multi-model-client-architecture)
4. [Authentication and Connection](#4-authentication-and-connection)
5. [Data Plane API](#5-data-plane-api-inference-and-sessions)
6. [Control Plane API](#6-control-plane-api-administration)
7. [Data Contracts and Payload Size Limits](#7-data-contracts-and-payload-size-limits)
8. [Gateway Status and Telemetry](#8-gateway-status-and-telemetry)
9. [Session Lifecycle and Network Resilience](#9-session-lifecycle-and-network-resilience)
10. [Error Handling and Mitigations](#10-error-handling-and-mitigations)
11. [Raw SignalR C# Example](#11-raw-signalr-c-example-custom-or-control-plane)
12. [Server Configuration Reference](#12-server-configuration-reference)

## 1. Choosing an Integration Path

InstantAIGate ships two complementary NuGet packages for .NET 10 consumers and remains fully
accessible to any SignalR-capable language (TypeScript/JavaScript, Python, Go, Rust, Java).

| Integration approach | Package / transport | Best fit |
| --- | --- | --- |
| Official .NET SDK (recommended) | `InstantAIGate.Client` (depends on `InstantAIGate.Core`) | Production .NET services needing chat streaming, multimodal prompts, embeddings, telemetry, KV-cache strategies, checkpointed Map-Reduce, verified context surgery, and push observability without writing SignalR boilerplate. |
| Contracts only (.NET) | `InstantAIGate.Core` + `Microsoft.AspNetCore.SignalR.Client` | Custom transport wrappers or Control Plane mutation tooling (`IGatewayHubAdmin`). |
| Non-.NET clients | Official SignalR client for the target language | Web/Node.js, Python, Go, or Rust clients talking directly to `/hub/gateway` using the JSON wire contracts in sections 5–7. |

The SDK's governing invariant: **no consumer should have to call the SignalR hub directly** for a
standard scenario. Anything that still requires hand-written hub invocations is treated as an SDK
gap, not as an integration pattern.

## 2. Official .NET SDK (`InstantAIGate.Client`)

```
dotnet add package InstantAIGate.Client
```

### 2.1 Dependency Injection Registration

`AddInstantAIGateClient` validates `GatewayOptions` at startup (`PostConfigure`) and registers the
shared SignalR connection plus the capability-segregated clients as singletons, so all consumers
share one authenticated hub transport.

```csharp
using InstantAIGate.Client.Configuration;
using InstantAIGate.Client.DependencyInjection;

builder.Services.AddInstantAIGateClient(options =>
{
    options.BaseUrl = "http://localhost:5000";
    options.HubPath = "/hub/gateway";              // Default
    options.ApiKey = builder.Configuration["Gateway:ApiKey"]!;
    options.ClientId = "my-service";               // Prefix for generated session IDs
    options.LlmRepoId = "";                        // Empty = gateway's primary generative model
    options.EmbeddingRepoId = "";                  // Empty = auto-routed embedding model
    options.ExpectedEmbeddingDimension = 1024;     // Optional fail-fast vector width guard
    options.ContextPolicy = ChatContextPolicy.Stateless;
    options.StreamCompletionGracePeriod = TimeSpan.FromSeconds(10);
});
```

Registered services:

- `IGatewayConnection` — shared, thread-safe, lazy `HubConnection` manager with Bearer auth,
  reconnect backoff (`ReconnectDelays`), and `EnsureReadyAsync` readiness gating. Readiness is fed
  by the server's `ReceiveGatewayStatus` push, so a steady-state turn costs no readiness round-trip.
- `IChatClientFactory` — creates `IChatClient` instances from a `ChatContextPolicy` or a custom
  `IChatContextStrategy`.
- `IChatMapReduceClient` — checkpointed Map-Reduce over a pinned KV-cache prefix.
- `IGatewayEmbeddingClient` — single and sequential batch embeddings with lazy dimension validation.
- `IGatewayTelemetryClient` — read-only Data Plane inspection.

Two capabilities are **opt-in** and are never registered by `AddInstantAIGateClient`:

```csharp
// Read-only Admin Plane telemetry: requires an Admin-role key and owns a separate connection.
builder.Services.AddInstantAIGateDiagnostics(options =>
{
    options.BaseUrl = "http://localhost:5000";
    options.AdminHubPath = "/hub/gateway";   // Supplied from server configuration, no invented default
    options.ApiKey = builder.Configuration["Gateway:AdminApiKey"]!;
});

// Model download progress: reuses the existing Data Plane connection.
builder.Services.AddInstantAIGateModelTransfer();
```

Why separate: admin telemetry needs a credential that Data Plane consumers must not be forced to
hold, and download observation is only needed by installers and first-run flows.

### 2.2 Chat Completion and Streaming (`IChatClient`)

Select the KV-cache lifecycle policy explicitly and always dispose the client with `await using`
so retained server sessions are released cleanly.

```csharp
using InstantAIGate.Client.Chat;
using InstantAIGate.Client.Configuration;
using InstantAIGate.Core.Dtos.Inference;

// Stateless: isolates each turn in a fresh session and hard-destroys it immediately.
await using IChatClient stateless = chatFactory.Create(ChatContextPolicy.Stateless);
string summary = await stateless.CompleteAsync("Summarize zero-trust signing in two sentences.", ct);

// Conversational: retains KV-cache across turns and calls LeaveSession on DisposeAsync.
await using IChatClient chat = chatFactory.Create(ChatContextPolicy.Conversational);
await foreach (string token in chat.StreamAsync("Explain KV-cache rollback.", ct))
{
    Console.Write(token);
}

// Multimodal prompt (requires a loaded VLM and sufficient MaximumReceiveMessageBytes for base64).
byte[] imageBytes = await File.ReadAllBytesAsync("diagram.png", ct);
var multimodal = new ChatMessage("user", new MessageContent[]
{
    new ImageBase64Content(Convert.ToBase64String(imageBytes), "image/png"),
    new TextContent("Describe the architecture shown in this diagram.")
});
string analysis = await chat.CompleteAsync(multimodal, ct);
```

`ChatClientExtensions` provides plain-string overloads and pull-based
`IAsyncEnumerable<string> StreamAsync(...)` adapters. The callback-based
`IChatClient.StreamAsync(message, onToken, ct)` contract is unchanged; the enumerable surface is an
extension on top of it.

### 2.3 Pluggable KV-Cache Context Strategies (`IChatContextStrategy`)

| Strategy | Lifecycle behavior | When to use |
| --- | --- | --- |
| `StatelessChatContextStrategy` (`ChatContextPolicy.Stateless`) | `JoinSession` before each turn, `DestroySession` immediately after. | Independent single-shot prompts and batch jobs with zero cross-request retention. |
| `ConversationalChatContextStrategy` (`ChatContextPolicy.Conversational`) | `JoinSession` once, retains KV-cache across turns, `LeaveSession` on disposal. Seals each turn by reading `GetSessionTokenCount` to maintain a verified baseline. | Multi-turn interactive chat without re-evaluating dialogue history. |
| `CheckpointedChatContextStrategy` | First turn warms and pins the prefix; every later turn rolls back to the pinned position and verifies exact token-count equality. `DestroySession` on disposal. | Fan-out workloads (Map-Reduce, batch review) sharing a heavy system prefix across isolated queries. |
| `TokenLedgerChatContextStrategy` | Retains the session and records a verified per-turn token ledger (`TurnSpans`, `PastTokens`, `PrefixEndPos`) plus both sides of every turn. `LeaveSession` on disposal. | Long-lived dialogues that need context surgery (trim / compact / reset). |

`ChatContextPolicy` exposes only `Stateless` and `Conversational`. `CheckpointedChatContextStrategy`
and `TokenLedgerChatContextStrategy` are constructed explicitly and passed to
`chatFactory.Create(strategy)` — surgery in particular requires the consumer to hold the ledger
instance.

```csharp
var ledger = new TokenLedgerChatContextStrategy();
await using IChatClient chat = chatFactory.Create(ledger);
```

Both session-retaining strategies are reconnect-strict: when the transport connection identity
changes they re-join and verify the retained token count against the last verified baseline. A
shortfall throws `GatewaySessionLostException` instead of silently continuing on an evicted cache.

You can also implement `IChatContextStrategy` directly (`PrepareTurnAsync`, `SealTurnAsync`,
`CloseAsync`) and pass it to `chatFactory.Create(customStrategy)`.

### 2.4 Checkpointed Map-Reduce (`IChatMapReduceClient`)

Automates warm-up, per-chunk evaluation with KV-cache rollback, hierarchical tree reduction,
streaming final synthesis, and recovery when the gateway session is lost mid-pipeline (recreating
the session and re-warming the prefix while keeping already collected summaries).

```csharp
var request = new ChatMapReduceRequest
{
    WarmupMessage = new ChatMessage("system", "You are a Principal Software Architect reviewing code diffs."),
    MapMessages = chunks.Select(c => new ChatMessage("user", $"Summarize architectural changes:\n{c}")).ToList(),
    FinalPromptFactory = aggregated => new ChatMessage("user", $"Write concise release notes from these notes:\n- {aggregated}"),
    MaxAggregatedChars = 6000,   // Triggers hierarchical tree reduction when exceeded
    ReduceGroupSize = 3,         // Summaries compressed per intermediate turn
    MaxTurnAttempts = 2,         // Retries recoverable session loss without duplicating streamed tokens
    Progress = new Progress<MapReduceProgress>(p =>
        Console.WriteLine($"[{p.Phase}] {p.Completed}/{p.Total}: {p.Message}"))
};

await foreach (string token in mapReduceClient.StreamAsync(request, ct))
{
    Console.Write(token);
}
```

Chunking and prompt construction stay in the caller's domain; the SDK owns only the KV-cache
lifecycle, aggregation mechanics, and failure recovery.

### 2.5 Embeddings (`IGatewayEmbeddingClient`)

```csharp
int dim = await embeddingClient.GetDimensionAsync(ct);
var single = await embeddingClient.EmbedAsync("Deterministic KV-cache management", normalize: true, cancellationToken: ct);
var batch = await embeddingClient.EmbedBatchAsync(["chunk 1", "chunk 2"], normalize: true, cancellationToken: ct);
```

When `GatewayOptions.ExpectedEmbeddingDimension` is configured, the client validates both the server
model dimension (lazily, once) and every returned `EmbeddingResponse.EmbeddingDimension`, throwing
`InvalidOperationException` on mismatch before corrupting a downstream vector store.

`EmbedBatchAsync` is sequential: one network round-trip per chunk. For throughput, use the
bounded-parallel extension — the interface itself is unchanged:

```csharp
using InstantAIGate.Client.Embeddings;

IReadOnlyList<EmbeddingResponse> vectors = await embeddingClient.EmbedBatchParallelAsync(
    chunks,
    new EmbeddingBatchOptions(MaxConcurrency: 4)
    {
        MaxRetryAttempts = 3,
        RetryBaseDelay = TimeSpan.FromMilliseconds(200)
    },
    new Progress<EmbeddingBatchProgress>(p => Console.WriteLine($"{p.Completed}/{p.Total}")),
    ct);
```

Guarantees: results keep input order regardless of completion order; concurrency never exceeds the
configured window; queue-capacity rejections are retried with exponential backoff instead of
failing the batch. Concurrency and retry policy come from consumer configuration, never from
hardcoded SDK limits.

### 2.6 Read-Only Data Plane Telemetry (`IGatewayTelemetryClient`)

```csharp
var status = await telemetryClient.GetGatewayStatusAsync(ct);
var loadedModels = await telemetryClient.GetLoadedModelsDetailsAsync(ct);
var activeModel = await telemetryClient.GetActiveModelDetailsAsync(ct);
int cachedTokens = await telemetryClient.GetSessionTokenCountAsync(chat.SessionId, ct);
```

### 2.7 Per-Turn Diagnostics (`IChatDiagnosticsClient`)

`IChatClient` deliberately drops wire metadata to stay minimal. Consumers that need the termination
reason or the post-turn cache size opt in through a capability check instead of a breaking change.

```csharp
using InstantAIGate.Client.Chat;

if (chat.SupportsDiagnostics())
{
    IChatDiagnosticsClient diagnostics = chat.AsDiagnostics();

    await foreach (ChatTokenDelta delta in diagnostics.StreamDetailedAsync(new ChatMessage("user", "Explain."), ct))
    {
        if (delta.IsDone)
        {
            Console.WriteLine($"finish reason: {delta.FinishReason}");
        }
        else
        {
            Console.Write(delta.Content);
        }
    }

    ChatTurnResult turn = await diagnostics.CompleteDetailedAsync(new ChatMessage("user", "Summarize."), ct);
    // turn.FinishReason distinguishes a normal stop from an interrupted generation.
    // turn.PastTokens costs exactly one additional GetSessionTokenCount read after the turn seals.
}
```

`AsDiagnostics()` throws `NotSupportedException` on implementations without the diagnostics surface,
so a missing capability fails loudly rather than degrading to buffered text.

### 2.8 Context Surgery (`IChatContextSurgery`)

Surgery mutates a retained session's KV-cache without recreating the chat client. It requires a
`TokenLedgerChatContextStrategy` the consumer owns, because the Data Plane exposes neither turn
boundaries nor turn text.

```csharp
using InstantAIGate.Client.Context;

var ledger = new TokenLedgerChatContextStrategy();
await using IChatClient chat = chatFactory.Create(ledger);

// The first sealed turn establishes the system prefix; later turns append the conversation.
await chat.CompleteAsync(new ChatMessage("system", "You are a precise assistant."), ct);
await chat.CompleteAsync(new ChatMessage("user", "First question."), ct);

var surgery = new GatewayChatContextSurgery(chat, ledger, connection, telemetry);

ContextSurgeryResult trimmed = await surgery.TrimAsync(keepRecentTurns: 4, ct);
ContextSurgeryResult cleared = await surgery.NukeAsync(ct);
```

`Compact` additionally takes the existing Map-Reduce pipeline and caller-supplied prompt factories.
The SDK owns the mechanics; the wording stays with the consumer.

```csharp
var surgery = new GatewayChatContextSurgery(chat, ledger, connection, telemetry, mapReduceClient,
    new ChatContextSurgeryOptions
    {
        PrefixMessage = new ChatMessage("system", "You are a precise assistant."),
        DistillPromptFactory = text => new ChatMessage("user", $"Condense:\n{text}"),
        FinalPromptFactory = notes => new ChatMessage("user", $"Merge into one summary:\n{notes}"),
        MaxAggregatedChars = 6000,
        ReduceGroupSize = 3,
        MaxTurnAttempts = 2
    });

ContextSurgeryResult compacted = await surgery.CompactAsync(ct);
```

Mechanism selection and guarantees:

| Operation | Mechanism | Availability |
| --- | --- | --- |
| `TrimAsync` | `Shift` — physical sliding-window eviction, then ledger rebaselining so a later trim can still address surviving turns | CPU / plain KV-cache profiles only |
| `TrimAsync` | `NotSupportedException` directing the caller to `CompactAsync` | FlashAttention or GPU offload (see G3 in section 10.4) |
| `CompactAsync` | `Destroy` — distill through Map-Reduce, destroy the session, re-warm the prefix and the summary | All profiles |
| `NukeAsync` | `Destroy` — full reset, verified `PastTokens == 0` | All profiles |

Every mutation reads the cached token count back from the gateway. A divergence between the client
ledger and the server KV-cache throws `GatewaySessionLostException` instead of silently corrupting
context. `ContextSurgeryMechanism.RollbackRedecode` is declared but reserved for wave 2.

Compaction requires a complete transcript: if a turn failed before producing a response, the ledger
records it as unknown and `CompactAsync` refuses rather than fabricating content.

### 2.9 Read-Only Admin Plane Diagnostics (`IGatewayDiagnosticsClient`)

Hardware memory, per-session throughput, and queue telemetry are exposed only through the
`GatewayAdmin` policy. The SDK wraps the read-only subset; Control Plane mutations remain out of
scope.

```csharp
DashboardTelemetrySnapshot snapshot = await diagnosticsClient.GetDashboardSnapshotAsync(ct);
Console.WriteLine($"{snapshot.Hardware.VramUsedBytes} / {snapshot.Hardware.VramTotalBytes}");

IReadOnlyList<SessionTelemetryDto> sessions = await diagnosticsClient.GetActiveSessionsAsync(ct);
InferenceMetrics queue = await diagnosticsClient.GetQueueMetricsAsync(ct);

await foreach (DashboardTelemetrySnapshot tick in diagnosticsClient.WatchDashboardAsync(ct))
{
    Console.WriteLine($"{tick.Hardware.CpuUsagePercent:F1}% CPU, {tick.Sessions.Count} session(s)");
}
```

`WatchDashboardAsync` consumes the server's periodic broadcast at its native cadence with zero
additional RPCs, restores its subscription after a reconnect (SignalR group membership is bound to
a connection), and always unsubscribes when the enumerator is disposed or cancelled.

### 2.10 Model Download Progress (`IModelTransferClient`)

```csharp
await foreach (GatewayStatusDetails status in transferClient.WatchDownloadAsync("qwen3-4b-instruct", ct))
{
    Console.WriteLine($"{status.ProgressPercentage:F1}% ({status.BytesPerSecond / 1048576:F1} MB/s)");
}
```

Progress is consumed from the existing `ReceiveGatewayStatus` push, so no polling and no second
progress channel are needed. The stream yields the current snapshot at subscription time, then each
transition, and completes when the target model becomes ready or faulted. Disposing or cancelling
the enumerator releases the server-side subscription.

### 2.11 Correctness Guarantees

- **Reconnect strictness.** A retained session is re-joined when the connection identity changes and
  verified against the last sealed token baseline; a shortfall fails loudly.
- **Authoritative stream termination.** The end of a turn is a terminal push (`IsDone`,
  `ReceiveError`, `ReceiveContextOverflow`, `ReceiveSessionClosed`) or a connection lifecycle event —
  never the return of the prompt RPC. `GatewayOptions.StreamCompletionGracePeriod` only bounds a
  server that returns without ever emitting a marker.
- **Turn isolation per connection.** Streaming turns hold a connection-scoped gate, so an
  operational error raised for one session cannot complete another session's channel. Consequence:
  streaming turns on the same connection are serialized; independent connections stay fully
  parallel. Embedding and telemetry RPCs fault their own invocations and are unaffected.
- **Verified mutations.** Surgery and checkpointed rollback read state back rather than assuming
  success, because the gateway reports several domain failures through a push callback instead of
  faulting the RPC.

## 3. Multi-Model Client Architecture

InstantAIGate hosts multiple models concurrently in the VRAM pool (for example a primary `LLM`/`VLM`
alongside a dedicated `Embedding` model).

### 3.1 Isolated Per-Model Context Pools

Every loaded model (`repoId`) maintains its own context pool (`MaxContexts`), lease counter, and
semaphore. High-throughput embedding requests never starve generative chat context slots.

### 3.2 Primary Model vs. Active Model Pool

- Primary generative model (`ActiveModelId`): the gateway tracks a primary non-embedding model.
- Loaded model pool (`ActiveModelIds`): all loaded and ready models.
- Runtime introspection: `GetLoadedModelsDetailsAsync` exposes `ContextSize`, `GpuLayers`,
  `TotalLayers`, `EmbeddingDimension`, `IsEmbedding`, and `ModelWeightsBytes`.

### 3.3 Per-Session Model Binding

Each stateful session is bound to a specific `repoId` via `JoinSession(sessionId, repoId)`. Passing
`""` routes to the primary generative model. One SignalR connection can multiplex sessions bound to
different models.

Native KV-caches cannot be shared across different model weights. Switching models requires closing
the old session (`LeaveSession` / `DestroySession`) and starting a new one for the target `repoId`.

### 3.4 Zero-Config Embedding Auto-Routing

Embedding calls are stateless. Through `EmbeddingModelResolver`:

- `""` routes to the loaded dedicated embedding model (`Embeddings == true` or `ModelType.Embedding`).
- A chat model's `repoId` is redirected to the dedicated embedding model when one is loaded.
- An explicit embedding `repoId` targets that exact model.

## 4. Authentication and Connection

All gateway endpoints — except HTTP health probes (`/health/*`) and Dashboard static assets
(`GET`/`HEAD` on `/`, `/index.html`, `/_framework*`, `/css*`, `/favicon.*`) — require a configured API
key validated in constant time by `ApiKeyAuthMiddleware`. Data Plane and Control Plane share the same
SignalR endpoint, separated by role-based access control.

Hub URL: `http(s)://<server>:<port>/hub/gateway` (SignalR negotiates WebSockets automatically).

| Policy / role | Access | Server configuration key |
| --- | --- | --- |
| `GatewayUser` (`User` or `Admin`) | Data Plane: inference, sessions, status, embeddings, download progress | `InstantAIGate:TenantApiKey` (or `Gateway:TenantApiKey`), or the Admin key |
| `GatewayAdmin` (`Admin`) | Control Plane: load/swap/unload models, VRAM purge, queue limits, GC, force-kill, dashboard telemetry, live logs | `InstantAIGate:AdminApiKey` (or `Gateway:AdminApiKey`) |

Token delivery: `Authorization: Bearer <token>` header, or `?access_token=<token>` query parameter
(standard for WebSocket / browser SignalR negotiation). Missing or unrecognized tokens are rejected
with `401 Unauthorized`.

The admin allow-list is deliberately restricted to `GET`/`HEAD`, so it can never be abused as a
generic auth bypass for `POST` to the same paths.

## 5. Data Plane API (Inference and Sessions)

Requires the `GatewayUser` policy.

### 5.1 Client-to-Server Methods (RPC)

| Method signature | Description |
| --- | --- |
| `JoinSession(string sessionId, string repoId)` | Creates or resumes a stateful session and binds it to the current `ConnectionId`. Empty `repoId` targets the primary model. |
| `LeaveSession(string sessionId)` | Soft-releases the session, clearing KV-cache and returning the native context to the model's idle pool. |
| `DestroySession(string sessionId)` | Hard-destroys the session, immediately freeing the native context slot (`SuppressPool = true`). |
| `SendPromptDelta(string sessionId, ChatMessage deltaMessage)` | Submits a delta and streams tokens via `ReceiveTokenDelta`. Rejects `ImageFileContent` with `HubException`. Declared without a `CancellationToken` (see G1). |
| `RollbackSession(string sessionId, int targetPosition)` | Truncates the KV-cache suffix `[targetPosition, PastTokens)` deterministically on both CPU and GPU/FlashAttention. |
| `ShiftSessionCache(string sessionId, int startPos, int count)` | Evicts `[startPos, startPos + count)` and shifts the remainder backward. Plain CPU KV-cache only; under FlashAttention/GPU offload the native guard rejects it and the failure arrives via `ReceiveError`. |
| `Task<int> GetSessionTokenCount(string sessionId)` | Returns the current cached token count (`PastTokens`). |
| `Task<GatewayStatusDetails> GetGatewayStatus()` | Returns an immutable operational snapshot including active models. |
| `Task<NativeModelDetails> GetActiveModelDetailsAsync()` | Hardware/runtime details for the primary active model. |
| `Task<IEnumerable<NativeModelDetails>> GetLoadedModelsDetailsAsync()` | Details for all models loaded in VRAM. |
| `SubscribeToModelDownload(string repoId)` | Joins `download_{repoId}` to receive `ReceiveDownloadProgress`. |
| `UnsubscribeFromModelDownload(string repoId)` | Leaves `download_{repoId}`. |
| `Task<EmbeddingResponse> GenerateEmbeddingsAsync(string repoId, EmbeddingRequest request)` | Generates dense vectors; auto-routes when `repoId` is `""`. Throws `HubException` on error or context overflow. |
| `Task<int> GetEmbeddingDimensionAsync(string repoId)` | Queries `n_embd`; auto-routes when `repoId` is `""`. |

### 5.2 Server-to-Client Events (Push)

| Event signature | Description |
| --- | --- |
| `ReceiveTokenDelta(SessionTokenDelta delta)` | Streamed text delta or completion marker (`IsDone = true`, `FinishReason = "stop"`). |
| `ReceiveContextOverflow(ContextOverflowReport report)` | Emitted when `PastTokens + IncomingTokens + ReservedTokens > ContextSize`. |
| `ReceiveError(string error)` | Operational failure for `JoinSession`, `SendPromptDelta`, `RollbackSession`, or `ShiftSessionCache`. Bare string with no session id and no code (see G2). |
| `ReceiveSessionClosed(string sessionId)` | Confirmation that `LeaveSession` or `DestroySession` completed. |
| `ReceiveDownloadProgress(DownloadProgress progress)` | Real-time download progress (requires subscription or Admin role). |
| `ReceiveGatewayStatus(GatewayStatusDetails status)` | Sent on connection and pushed on gateway state transitions; same-status updates are throttled. |
| `ReceiveQueuePosition(int position)` | Optional queue wait position notification. |

Protocol note on error delivery: `JoinSession`, `RollbackSession`, and `ShiftSessionCache` report
domain failures through `ReceiveError` rather than faulting the RPC task. A successful
`InvokeAsync` is therefore **not** proof of success. Custom clients performing checkpointed
workflows must verify post-mutation state with `GetSessionTokenCount`; the SDK does this
automatically in its checkpointed, conversational, and ledger strategies and in context surgery.

## 6. Control Plane API (Administration)

Requires the `GatewayAdmin` policy. The SDK wraps only the read-only observation subset
(`GetDashboardSnapshotAsync`, `GetActiveSessionsAsync`, `GetQueueMetricsAsync`,
`SubscribeToDashboardTelemetry` / `UnsubscribeFromDashboardTelemetry`) through
`IGatewayDiagnosticsClient`. All mutations below remain raw-hub operations owned by administrative
tooling such as the Installer or the Dashboard.

### 6.1 Client-to-Server Methods (RPC)

| Method signature | Description |
| --- | --- |
| `LoadModelAsync(string repoId, string? profileName)` | Loads a model alongside existing models. Embedding models auto-route to the `Embedding` profile via `HardwareProfilePolicy`. |
| `SwapModelAsync(string repoId, string? profileName)` | Type-scoped hot-swap: drains and unloads models of the same `ModelType`, then loads the new model. |
| `UnloadModelAsync(string repoId)` | Gracefully drains active context leases (15 s ceiling) and unloads the model. |
| `DownloadModelAsync(string repoId)` | Enqueues a background download job from `config/model_catalog.json`. |
| `PurgeIdleContextsAsync(string repoId)` | Frees pooled idle contexts for `repoId`, or across all loaded models when `""`. |
| `SetQueueLimitAsync(int limit)` | Updates the request queue concurrency limit (`limit > 0`). |
| `TriggerGarbageCollectionAsync()` | Forces managed LOH/SOH collection on the server. |
| `ForceKillSessionAsync(string sessionId)` | Immediately destroys a session and releases its native VRAM slot. |
| `Task<IEnumerable<ModelRegistryStatus>> GetModelsAsync()` | Registry status for all loaded models. |
| `Task<InferenceMetrics> GetQueueMetricsAsync()` | Active leases, pending requests, `MaxQueueSize`. |
| `Task<DashboardTelemetrySnapshot> GetDashboardSnapshotAsync()` | Full point-in-time snapshot (hardware, models, sessions, queue, status). |
| `SubscribeToDashboardTelemetry()` | Subscribes to the periodic `ReceiveDashboardTelemetry` broadcast and sends an immediate snapshot. |
| `UnsubscribeFromDashboardTelemetry()` | Unsubscribes from the broadcast. |
| `Task<IReadOnlyList<SessionTelemetryDto>> GetActiveSessionsAsync()` | Live telemetry for active and grace-period sessions. |

### 6.2 Server-to-Client Events (Push)

| Event signature | Description |
| --- | --- |
| `ReceiveLog(string level, string category, string msg)` | Live server and intercepted native (`llama.cpp` / `mtmd`) logs, admin group only. |
| `ReceiveMetrics(InferenceMetrics metrics, object details)` | Reactive updates when leases, queue depth, or loaded models change. |
| `ReceiveDashboardTelemetry(DashboardTelemetrySnapshot snap)` | Periodic comprehensive snapshot; requires `SubscribeToDashboardTelemetry`. |

## 7. Data Contracts and Payload Size Limits

### 7.1 Inbound SignalR Message Size Limit

SignalR's default inbound cap is 32 KB (`32768` bytes) — enough for text prompts, too small for
inline `image_base64`. `InstantAIGate:Gateway:MaximumReceiveMessageBytes` (backed by
`GatewayTransportOptions`) controls it:

- Default and floor: `32768` bytes. Values `<= 0` use the default; values below the floor are raised.
- Hard ceiling: `16777216` bytes (16 MiB). Larger values are clamped to preserve memory protection.
- For VLM base64 uploads, raise the limit (for example `4194304`), or pass `ImageUrlContent` so the
  server fetches and caches the asset through `MemoryAssetManager`.

### 7.2 `ChatMessage` and Polymorphic `MessageContent`

Passed to `SendPromptDelta`. The type discriminator property is `"type"`:

```json
{
  "role": "user",
  "parts": [
    { "type": "image_base64", "base64": "<base64-or-data-uri>", "mediaType": "image/png" },
    { "type": "image_url", "url": "https://example.com/image.jpg" },
    { "type": "text", "text": "What is in these images?" }
  ]
}
```

Supported discriminators: `text`, `image_base64`, `image_url`, `image_file`.

Security restriction: `image_file` is permitted only on the local in-process plane
(`InstantAIGate.Cli`). Remote SignalR clients sending `image_file` are rejected with `HubException`.

### 7.3 `SessionTokenDelta`

```json
{
  "sessionId": "my-service-8f3c...",
  "content": "Hello",
  "isDone": false,
  "finishReason": null
}
```

On completion the server sends `content: ""`, `isDone: true`, `finishReason: "stop"`. The SDK's
`ChatTokenDelta` preserves all three fields; `IChatClient` surfaces only non-empty content.

### 7.4 `EmbeddingRequest` and `EmbeddingResponse`

```json
// Request
{ "text": "String to embed", "normalize": true, "maxTokens": null }

// Response
{ "embedding": [0.012, -0.045], "tokenCount": 4, "embeddingDimension": 1024 }
```

### 7.5 `ContextOverflowReport`

```json
{
  "sessionId": "my-service-8f3c...",
  "pastTokens": 4000,
  "incomingTokens": 150,
  "reservedTokens": 256,
  "contextSize": 4096
}
```

`ContextOverflowReport` is a primitive-only projection of `ContextOverflowException`, because
`System.Text.Json` cannot serialize `System.Exception` derivatives. Call `report.ToException()` in
.NET clients to reconstruct the exception.

## 8. Gateway Status and Telemetry

`GatewayOperationalStatus`: `0 = Uninitialized`, `1 = ModelDownloading`, `2 = ModelLoading`,
`3 = Ready`, `4 = Faulted`.

```json
{
  "status": 3,
  "activeModelId": "qwen3-4b-instruct",
  "activeModelIds": ["qwen3-4b-instruct", "qwen3-embedding-0.6b"],
  "stageDescription": "Gateway ready. Primary chat model: 'qwen3-4b-instruct' (2 model(s) loaded).",
  "progressPercentage": 100.0,
  "downloadedBytes": 0,
  "totalBytes": 0,
  "bytesPerSecond": 0.0,
  "errorMessage": null,
  "timestamp": "2026-12-02T08:00:00Z"
}
```

Anonymous HTTP health probes:

- `GET /health/live` — liveness (`200 OK` while the host runs).
- `GET /health/ready` — readiness via `ModelReadyHealthCheck` (`200 OK` when a model is loaded and
  ready; `503 Service Unavailable` while downloading, loading, uninitialized, or faulted).

`GatewayStatusDetails` also carries download telemetry, which is why the SDK's
`IModelTransferClient.WatchDownloadAsync` can stream progress from the status push instead of a
separate polling loop.

## 9. Session Lifecycle and Network Resilience

InstantAIGate uses a connection-bound session architecture with a disconnect grace period.

- **Connection binding.** `JoinSession(sessionId, repoId)` binds the session to the current
  `ConnectionId`.
- **Disconnect grace period.** On disconnect the server arms a grace timer
  (`DisconnectGracePeriodSeconds`, default `30` s). The native KV-cache stays intact in VRAM.
- **Reconnection.** After reconnecting with a new `ConnectionId`, raw clients must re-invoke
  `JoinSession` for every active session to cancel eviction and preserve `PastTokens`.
- **Idle eviction.** Sessions idle beyond `IdleTimeoutMinutes` (default `3` min) are synchronized
  against the execution gate and returned to the model's context pool.

SDK behavior: the session-retaining strategies perform the re-join automatically **and verify** the
retained token count. If the grace period expired and the cache was evicted, the next turn throws
`GatewaySessionLostException`; the consumer must recreate the chat client (and re-warm the prefix
for checkpointed workloads) rather than continue on an empty or foreign cache.

TypeScript/JavaScript reconnection example for raw clients:

```javascript
const activeSessions = new Map(); // sessionId -> repoId
connection.onreconnected(async () => {
    for (const [sessionId, repoId] of activeSessions.entries()) {
        await connection.invoke("JoinSession", sessionId, repoId);
    }
});
```

## 10. Error Handling and Mitigations

### 10.1 Context Overflow

- Preferred on CPU and GPU/FlashAttention: `RollbackSession(sessionId, targetPosition)` to truncate
  back to a known checkpoint (for example the end of the system prefix).
- CPU-only sliding window: when `FlashAttention` is `false` and GPU offload is disabled,
  `ShiftSessionCache(sessionId, startPos, count)` excises older turns while preserving the prefix.
- Reset: `DestroySession(sessionId)` and start a new session.

In the SDK these map to `IChatContextSurgery.TrimAsync` (CPU profiles), `CompactAsync` (all
profiles), and `NukeAsync`.

### 10.2 Degenerate Repetition Loops

`LlamaInference` monitors generated tokens with `RepetitionGuard` (24-token n-gram window, maximum
6 recurrences). On detection, generation stops cleanly, appends
`\n[generation stopped: repetitive loop detected]`, and emits `IsDone = true`. Consumers that need
to distinguish this from a normal stop should read `FinishReason` through `IChatDiagnosticsClient`.

### 10.3 HTTP Middleware Errors

- `401 Unauthorized` — missing or invalid Bearer / `access_token` API key.
- `429 Too Many Requests` — inference queue capacity reached (`QueueFullException`). The SDK's
  parallel embedding extension treats this as retryable with backoff.
- `503 Service Unavailable` — target model draining/unloading or inactive, or `/health/ready` not yet
  healthy.
- `504 Gateway Timeout` — timed out waiting for an inference execution slot.

### 10.4 Known Wire-Contract Limitations

These are limitations of the published contract, not SDK defects. They are recorded in
`docs/adr/ADR-0001-gateway-wire-contract-gaps.md` and require a coordinated Server + Core + Client
release.

| Gap | Effect on consumers |
| --- | --- |
| **G1** — generation cancellation never reaches the server | `SendPromptDelta` has no `CancellationToken` and the Data Plane has no stop method. A local "Stop" cancels enumeration only; the server keeps decoding. `ForceKillSessionAsync` is Admin-only and destroys the slot, so it is not a dialogue-safe stop. |
| **G2** — operational errors carry no addressee and no code | `ReceiveError` is a bare string, hence the SDK's per-connection turn gate and substring-based retry classification. |
| **G3** — faithful KV-cache re-decode is not expressible | `SendPromptDelta` accepts no `InferenceSettings`, and no token-restore primitive is exposed on the hub. `Trim` therefore refuses on FlashAttention / GPU profiles and directs the caller to `CompactAsync`; the SDK never substitutes regenerated content for a promised content-preserving operation. |

## 11. Raw SignalR C# Example (Custom or Control Plane)

For standard .NET Data Plane workloads prefer `InstantAIGate.Client` (section 2). Use a raw
`HubConnection` with `InstantAIGate.Core` when building custom transports or Control Plane tooling.

```csharp
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Dtos.Status;
using Microsoft.AspNetCore.SignalR.Client;

var connection = new HubConnectionBuilder()
    .WithUrl("http://localhost:5000/hub/gateway", options =>
    {
        options.AccessTokenProvider = () => Task.FromResult<string?>("your-admin-or-tenant-key");
    })
    .WithAutomaticReconnect()
    .Build();

var tcs = new TaskCompletionSource();

connection.On<SessionTokenDelta>("ReceiveTokenDelta", delta =>
{
    if (!delta.IsDone) Console.Write(delta.Content);
    else tcs.TrySetResult();
});

connection.On<ContextOverflowReport>("ReceiveContextOverflow", report =>
    tcs.TrySetException(report.ToException()));

connection.On<string>("ReceiveError", err =>
    tcs.TrySetException(new InvalidOperationException(err)));

await connection.StartAsync();

// 1. Embeddings (auto-routed to the loaded embedding model)
var emb = await connection.InvokeAsync<EmbeddingResponse>(
    "GenerateEmbeddingsAsync", "", new EmbeddingRequest("Search query", Normalize: true));
Console.WriteLine($"Vector dimension: {emb.EmbeddingDimension}");

// 2. Stateful chat session (auto-routed to the primary generative model)
string sessionId = $"custom-{Guid.NewGuid():N}";
await connection.InvokeAsync("JoinSession", sessionId, "");
await connection.InvokeAsync("SendPromptDelta", sessionId, new ChatMessage("user", "Hello!"));
await tcs.Task;

// 3. Cleanup
await connection.InvokeAsync("LeaveSession", sessionId);
await connection.StopAsync();
```

Note that a raw client must implement its own post-mutation verification and reconnect handling;
this is exactly the duplication the SDK exists to remove.

## 12. Server Configuration Reference

Key `src/InstantAIGate.Server/appsettings.json` settings that influence client behavior:

```json
{
  "InstantAIGate": {
    "AdminApiKey": "ChangeMeSuperSecureAdminApiKey123",
    "TenantApiKey": "ChangeMeTenantApiKey",
    "Storage": {
      "ModelsDirectory": "C:\\models"
    },
    "Sessions": {
      "DisconnectGracePeriodSeconds": 30,
      "IdleTimeoutMinutes": 3
    },
    "Gateway": {
      "MaximumReceiveMessageBytes": 32768,
      "EnableDetailedErrors": true
    },
    "StartupModel": {
      "Enabled": true,
      "Models": [
        { "RepoId": "qwen3-4b-instruct", "Profile": "Default" },
        { "RepoId": "qwen3-embedding-0.6b", "Profile": "Embedding" }
      ]
    },
    "HardwareProfiles": {
      "Default": {
        "GpuLayerCount": 99,
        "ContextSize": 4096,
        "BatchSize": 512,
        "Threads": 8,
        "FlashAttention": true,
        "Embeddings": false,
        "KvCacheQuantization": "Q8_0",
        "MaxContexts": 4
      },
      "Embedding": {
        "GpuLayerCount": 99,
        "ContextSize": 2048,
        "BatchSize": 512,
        "Threads": 8,
        "FlashAttention": true,
        "Embeddings": true,
        "KvCacheQuantization": "Q8_0",
        "MaxContexts": 4
      }
    }
  }
}
```

- `Gateway:MaximumReceiveMessageBytes` — effective inbound SignalR limit, clamped to
  `[32768, 16777216]` bytes (32 KB – 16 MiB). Raise it for `image_base64` payloads.
- `Gateway:EnableDetailedErrors` — defaults to `true` so RPC failure causes propagate cleanly to
  clients and the Dashboard operation journal.
- `Sessions:DisconnectGracePeriodSeconds` — how long a disconnected session's KV-cache survives.
  The SDK's reconnect verification is what detects expiry.
- `HardwareProfiles:*:FlashAttention` — when `true` (or when GPU layers are offloaded),
  `ShiftSessionCache` is rejected by the native guard (`llama_memory_can_shift == false`). Clients
  must use `RollbackSession`, and the SDK's `TrimAsync` refuses with a directive to use
  `CompactAsync`. Because the shipped default profile enables FlashAttention with full GPU offload,
  this is the common case, not an edge case.
