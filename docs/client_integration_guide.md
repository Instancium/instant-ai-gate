# InstantAIGate — Client Integration Guide

Version: 1.9.0 (Multi-Model Runtime, Wave 2 Wire Contract, Claim-Check Attachments, Official .NET SDK)

Target audience: backend and frontend developers integrating client applications with the
InstantAIGate Gateway through the official .NET SDK (`InstantAIGate.Client` + optional
`InstantAIGate.Client.Imaging`) or raw SignalR + HTTP clients.

This document covers the architecture, the official .NET SDK, the SignalR and HTTP Claim-Check
wire protocols, data contracts, payload limits, error handling, and the server configuration
parameters that affect client integrations.

## Table of Contents

1. [Choosing an Integration Path](#1-choosing-an-integration-path)
2. [Official .NET SDK](#2-official-net-sdk-instantaigateclient)
3. [Multi-Model Client Architecture](#3-multi-model-client-architecture)
4. [Authentication and Connection](#4-authentication-and-connection)
5. [Data Plane API](#5-data-plane-api-inference-and-sessions)
6. [Control Plane API](#6-control-plane-api-administration)
7. [Data Contracts, Claim-Check Attachments and Payload Limits](#7-data-contracts-claim-check-attachments-and-payload-limits)
8. [Gateway Status and Telemetry](#8-gateway-status-and-telemetry)
9. [Session Lifecycle and Network Resilience](#9-session-lifecycle-and-network-resilience)
10. [Error Handling and Mitigations](#10-error-handling-and-mitigations)
11. [Raw SignalR C# Example](#11-raw-signalr-c-example-custom-or-control-plane)
12. [Server Configuration Reference](#12-server-configuration-reference)

## 1. Choosing an Integration Path

InstantAIGate ships three complementary NuGet packages for .NET 10 consumers and remains fully
accessible to any SignalR-capable language (TypeScript/JavaScript, Python, Go, Rust, Java).

| Integration approach | Package / transport | Best fit |
| --- | --- | --- |
| Official .NET SDK (recommended) | `InstantAIGate.Client` (depends on `InstantAIGate.Core`) | Production .NET services needing chat streaming, Claim-Check binary attachments, embeddings, telemetry, KV-cache strategies, checkpointed Map-Reduce, verified context surgery, model multiplexing, and push observability without writing SignalR boilerplate. |
| Optional Imaging Extension (.NET) | `InstantAIGate.Client.Imaging` (depends on `SkiaSharp`) | Multimodal desktop/backend clients that need budget-aware image resizing and JPEG re-encoding tailored to vision encoder patch budgets (`Original`, `High`, `Balanced`, `Compact`) with Zero-Mutation defaults. |
| Contracts only (.NET) | `InstantAIGate.Core` + `Microsoft.AspNetCore.SignalR.Client` | Custom transport wrappers or Control Plane mutation tooling (`IGatewayHubAdmin`). |
| Non-.NET clients | Official SignalR client + standard HTTP client | Web/Node.js, Python, Go, or Rust clients talking directly to `/hub/gateway` and `POST /api/attachments` using the contracts in sections 5–7. |

The SDK's governing invariant: **no consumer should have to call the SignalR hub directly** for a
standard scenario. Anything that still requires hand-written hub invocations is treated as an SDK
gap, not as an integration pattern.

## 2. Official .NET SDK (`InstantAIGate.Client`)

```bash
dotnet add package InstantAIGate.Client
# Optional SkiaSharp image compression extension for VLM workloads:
dotnet add package InstantAIGate.Client.Imaging
```

### 2.1 Dependency Injection Registration

`AddInstantAIGateClient` validates `GatewayOptions` at startup (`PostConfigure`) and registers the
shared SignalR connection, Claim-Check attachment client, and capability-segregated clients as
singletons.

```csharp
using InstantAIGate.Client.Configuration;
using InstantAIGate.Client.DependencyInjection;
using InstantAIGate.Client.Imaging.DependencyInjection;

builder.Services.AddInstantAIGateClient(options =>
{
    options.BaseUrl = "http://localhost:5000";
    options.HubPath = "/hub/gateway";                  // Default
    options.AttachmentsPath = "/api/attachments";      // Default HTTP Claim-Check route
    options.InlineAttachmentThresholdBytes = 16_384;   // 16 KiB inline fallback (0 = always HTTP)
    options.ApiKey = builder.Configuration["Gateway:ApiKey"]!;
    options.ClientId = "my-service";                   // Prefix for generated session IDs
    options.LlmRepoId = "";                            // Empty = gateway's primary generative model
    options.EmbeddingRepoId = "";                      // Empty = auto-routed embedding model
    options.ExpectedEmbeddingDimension = 1024;         // Optional fail-fast vector width guard
    options.ContextPolicy = ChatContextPolicy.Stateless;
    options.StreamCompletionGracePeriod = TimeSpan.FromSeconds(10);
});

// Optional: register SkiaImageContextCompressor (from InstantAIGate.Client.Imaging).
builder.Services.AddInstantAIGateImaging();
```

Registered services:

- `IGatewayConnection` — shared, thread-safe, lazy `HubConnection` manager with Bearer auth,
  reconnect backoff (`ReconnectDelays`), and `EnsureReadyAsync` readiness gating fed by
  `ReceiveGatewayStatus` pushes.
- `IGatewayConnectionPool` — creates dedicated, caller-owned `IGatewayConnection` instances for
  multi-connection concurrency and benchmarks.
- `IGatewayAttachmentClient` — uploads binary payloads to `POST /api/attachments` and prepares
  lightweight `AttachmentRefContent` parts (with optional inline threshold fallback).
- `IChatClientFactory` — creates `IChatClient` instances from a `ChatContextPolicy` or a custom
  `IChatContextStrategy`.
- `IChatMapReduceClient` — checkpointed Map-Reduce over a pinned KV-cache prefix.
- `IGatewayEmbeddingClient` — single and sequential batch embeddings with lazy dimension validation.
- `IGatewayStatusWatcher` — unfiltered push observer for global gateway readiness transitions.
- `IGatewayTelemetryClient` — read-only Data Plane inspection plus `WatchStatusAsync`.

Two capabilities remain **opt-in** and are never registered by `AddInstantAIGateClient`:

```csharp
// Read-only Admin Plane telemetry: requires an Admin-role key and owns a separate connection.
builder.Services.AddInstantAIGateDiagnostics(options =>
{
    options.BaseUrl = "http://localhost:5000";
    options.AdminHubPath = "/hub/gateway";   // Supplied from server configuration, no invented default
    options.ApiKey = builder.Configuration["Gateway:AdminApiKey"]!;
});

// Per-model download progress: reuses the existing Data Plane connection.
builder.Services.AddInstantAIGateModelTransfer();
```

### 2.2 Chat Completion, Streaming & Multimodal Attachments (`IChatClient` + `IGatewayAttachmentClient`)

Select the KV-cache lifecycle policy explicitly and always dispose the client with `await using`
so retained server sessions are released cleanly.

```csharp
using InstantAIGate.Client.Attachments;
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

// Multimodal prompt via Claim-Check HTTP staging (recommended for real images):
byte[] imageBytes = await File.ReadAllBytesAsync("diagram.png", ct);
ChatMessage multimodal = await attachmentClient.PrepareMessageAsync(
    role: "user",
    text: "Describe the architecture shown in this diagram.",
    attachments: [new BinaryAttachment(imageBytes, "image/png")],
    cancellationToken: ct);
string analysis = await chat.CompleteAsync(multimodal, ct);
```

Cancelling `ct` during `StreamAsync` or `CompleteAsync` dispatches a best-effort `CancelGeneration`
RPC so the server stops native decoding gracefully while keeping the session KV-cache intact.

### 2.3 Pluggable KV-Cache Context Strategies (`IChatContextStrategy`)

| Strategy | Lifecycle behavior | When to use |
| --- | --- | --- |
| `StatelessChatContextStrategy` (`ChatContextPolicy.Stateless`) | `JoinSession` before each turn, `DestroySession` immediately after. | Independent single-shot prompts and batch jobs with zero cross-request retention. |
| `MeasuredStatelessChatContextStrategy` | `JoinSession`, reads authoritative `GetSessionTokenCount` (`LastTurnTokens`), then hard-destroys via `DestroySession`. | Stateless benchmarks and throughput instrumentation needing exact token counts. |
| `ConversationalChatContextStrategy` (`ChatContextPolicy.Conversational`) | `JoinSession` once, retains KV-cache across turns, `LeaveSession` on disposal. Seals each turn by reading `GetSessionTokenCount` to maintain a verified baseline. | Multi-turn interactive chat without re-evaluating dialogue history. |
| `CheckpointedChatContextStrategy` | First turn warms and pins the prefix; every later turn rolls back to the pinned position and verifies exact token-count equality. `DestroySession` on disposal. | Fan-out workloads (Map-Reduce, batch review) sharing a heavy system prefix across isolated queries. |
| `TokenLedgerChatContextStrategy` | Retains the session and records a verified per-turn token ledger (`TurnSpans`, `PastTokens`, `PrefixEndPos`) plus both sides of every turn. `LeaveSession` on disposal. | Long-lived dialogues that need context surgery (trim / compact / reset). |

Pair `TokenLedgerChatContextStrategy` with `PrefixWarmedSessionGuard` when you configure a system
prompt: it guarantees turn 0 pins the system prefix (rather than the first user question) and
automatically re-warms after `NukeAsync`.

```csharp
var ledger = new TokenLedgerChatContextStrategy();
await using IChatClient chat = chatFactory.Create(ledger);
using var guard = new PrefixWarmedSessionGuard(chat, ledger, new ChatMessage("system", "You are concise."));

await guard.EnsurePrefixWarmedAsync(ct);
```

### 2.4 Model Multiplexing & Connection Pools

- **`ScopedModelGatewayConnection`:** wraps the shared `IGatewayConnection` with per-session
  `LlmRepoId` / `EmbeddingRepoId` overrides without opening extra SignalR sockets; disposing the
  wrapper leaves the shared connection alive.
- **`IGatewayConnectionPool`:** clones validated `GatewayOptions` into dedicated, caller-owned
  `IGatewayConnection` instances with distinct `ClientId` suffixes for parallel stress or benchmark
  runs.

```csharp
await using var vlmConn = new ScopedModelGatewayConnection(sharedConnection, llmRepoId: "qwen3-vl-8b-instruct");
await using IGatewayConnection isolated = connectionPool.CreateIsolatedConnection(
    llmRepoId: "qwen3-4b-instruct",
    clientIdSuffix: "bench-1");
```

### 2.5 Checkpointed Map-Reduce (`IChatMapReduceClient`)

Automates warm-up, per-chunk evaluation with KV-cache rollback, hierarchical tree reduction,
streaming final synthesis, and recovery when the gateway session is lost mid-pipeline.

```csharp
var request = new ChatMapReduceRequest
{
    WarmupMessage = new ChatMessage("system", "You are a Principal Software Architect reviewing code diffs."),
    MapMessages = chunks.Select(c => new ChatMessage("user", $"Summarize architectural changes:\n{c}")).ToList(),
    FinalPromptFactory = aggregated => new ChatMessage("user", $"Write concise release notes from these notes:\n- {aggregated}"),
    MaxAggregatedChars = 6000,
    ReduceGroupSize = 3,
    MaxTurnAttempts = 2,
    Progress = new Progress<MapReduceProgress>(p =>
        Console.WriteLine($"[{p.Phase}] {p.Completed}/{p.Total}: {p.Message}"))
};

await foreach (string token in mapReduceClient.StreamAsync(request, ct))
{
    Console.Write(token);
}
```

### 2.6 Embeddings (`IGatewayEmbeddingClient`)

```csharp
int dim = await embeddingClient.GetDimensionAsync(ct);
var single = await embeddingClient.EmbedAsync("Deterministic KV-cache management", normalize: true, cancellationToken: ct);
var batch = await embeddingClient.EmbedBatchAsync(["chunk 1", "chunk 2"], normalize: true, cancellationToken: ct);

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

### 2.7 Read-Only Data Plane Telemetry & Push Status (`IGatewayTelemetryClient`)

```csharp
var status = await telemetryClient.GetGatewayStatusAsync(ct);
var loadedModels = await telemetryClient.GetLoadedModelsDetailsAsync(ct);
var activeModel = await telemetryClient.GetActiveModelDetailsAsync(ct);
int cachedTokens = await telemetryClient.GetSessionTokenCountAsync(chat.SessionId, ct);

// Unfiltered push readiness stream without polling:
await foreach (GatewayStatusDetails update in telemetryClient.WatchStatusAsync(ct))
{
    Console.WriteLine($"{update.Status} ({update.ActiveModelId})");
}
```

### 2.8 Per-Turn Diagnostics (`IChatDiagnosticsClient`)

```csharp
using InstantAIGate.Client.Chat;

if (chat.SupportsDiagnostics())
{
    IChatDiagnosticsClient diagnostics = chat.AsDiagnostics();

    await foreach (ChatTokenDelta delta in diagnostics.StreamDetailedAsync(new ChatMessage("user", "Explain."), ct))
    {
        if (delta.IsDone)
        {
            Console.WriteLine($"finish reason: {delta.FinishReason}"); // stop | length | cancelled | repetition_loop
        }
        else
        {
            Console.Write(delta.Content);
        }
    }

    ChatTurnResult turn = await diagnostics.CompleteDetailedAsync(new ChatMessage("user", "Summarize."), ct);
}
```

### 2.9 Context Surgery (`IChatContextSurgery`)

Surgery mutates a retained session's KV-cache without recreating the chat client and verifies every
mutation against `GetSessionTokenCount`:

| Operation | Mechanism | Availability |
| --- | --- | --- |
| `TrimAsync` | `Shift` — physical sliding-window eviction (`ShiftSessionCache`) + ledger rebaselining | CPU / plain KV-cache profiles |
| `TrimAsync` | `RollbackRedecode` — `RollbackSession(prefixEnd)` + sequential `DecodeSessionMessages` prefill of retained turns | FlashAttention or GPU offload profiles |
| `CompactAsync` | `Destroy` — distill through Map-Reduce, destroy the session, re-warm the prefix and summary | All profiles |
| `NukeAsync` | `Destroy` — full reset, verified `PastTokens == 0` | All profiles |

```csharp
var surgery = new GatewayChatContextSurgery(chat, ledger, connection, telemetry, mapReduceClient,
    new ChatContextSurgeryOptions
    {
        PrefixMessage = new ChatMessage("system", "You are a precise assistant."),
        DistillPromptFactory = text => new ChatMessage("user", $"Condense:\n{text}"),
        FinalPromptFactory = notes => new ChatMessage("user", $"Merge into one summary:\n{notes}")
    });

ContextSurgeryResult trimmed = await surgery.TrimAsync(keepRecentTurns: 4, ct);
ContextSurgeryResult compacted = await surgery.CompactAsync(ct);
ContextSurgeryResult cleared = await surgery.NukeAsync(ct);
```

### 2.10 Read-Only Admin Plane Diagnostics (`IGatewayDiagnosticsClient`) & Download Progress (`IModelTransferClient`)

```csharp
DashboardTelemetrySnapshot snapshot = await diagnosticsClient.GetDashboardSnapshotAsync(ct);
IReadOnlyList<SessionTelemetryDto> sessions = await diagnosticsClient.GetActiveSessionsAsync(ct);
InferenceMetrics queue = await diagnosticsClient.GetQueueMetricsAsync(ct);

await foreach (DashboardTelemetrySnapshot tick in diagnosticsClient.WatchDashboardAsync(ct))
{
    Console.WriteLine($"{tick.Hardware.CpuUsagePercent:F1}% CPU, {tick.Sessions.Count} session(s)");
}

await foreach (GatewayStatusDetails status in transferClient.WatchDownloadAsync("qwen3-4b-instruct", ct))
{
    Console.WriteLine($"{status.ProgressPercentage:F1}% ({status.BytesPerSecond / 1048576:F1} MB/s)");
}
```

### 2.11 Optional Image Preparation (`InstantAIGate.Client.Imaging`)

```csharp
using InstantAIGate.Client.Imaging;

ImageContextCompressionResult prepared = imageCompressor.Compress(
    new ImageContextCompressionRequest(
        ImageBytes: rawPng,
        MediaType: "image/png",
        ContextWindowTokens: 8192,
        ImageCountInTurn: 1,
        Options: ImageContextCompressionOptions.FromPreset(ImageCompressionPreset.Balanced)));
```

`ImageContextCompressionOptions.Mode` defaults to `ImageCompressionMode.None` (Zero-Mutation pass-through).

### 2.12 Correctness Guarantees

- **True concurrent multi-session multiplexing.** Session-addressed `GatewayErrorEnvelope` routing
  eliminates connection-wide turn serialization; distinct sessions stream concurrently over a single
  `IGatewayConnection` without cross-faulting.
- **Graceful server-side cancellation.** Local cancellation sends `CancelGeneration`, halting native
  decoding cleanly with `FinishReason = "cancelled"` while preserving KV-cache state.
- **Reconnect strictness.** Retained sessions re-join on connection identity changes and verify
  retained token counts against the last verified baseline.
- **Authoritative stream termination.** End-of-stream is signaled by a terminal push callback or
  connection lifecycle event, never the return of `SendPromptDelta`.
- **Verified mutations.** Surgery and checkpointed rollback always verify post-mutation state via
  `GetSessionTokenCount`.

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
different models (using `ScopedModelGatewayConnection` in the SDK).

### 3.4 Zero-Config Embedding Auto-Routing

Embedding calls are stateless. Through `EmbeddingModelResolver`:

- `""` routes to the loaded dedicated embedding model (`Embeddings == true` or `ModelType.Embedding`).
- A chat model's `repoId` is redirected to the dedicated embedding model when one is loaded.
- An explicit embedding `repoId` targets that exact model.

## 4. Authentication and Connection

All gateway endpoints — except HTTP health probes (`/health/*`) and Dashboard static assets
(`GET`/`HEAD` on `/`, `/index.html`, `/_framework*`, `/css*`, `/favicon.*`) — require a configured API
key validated in constant time by `ApiKeyAuthMiddleware`. SignalR (`/hub/gateway`) and Claim-Check
HTTP uploads (`POST /api/attachments`) share the same authentication middleware and RBAC policies.

- SignalR Hub URL: `http(s)://<server>:<port>/hub/gateway`
- Claim-Check Upload URL: `POST http(s)://<server>:<port>/api/attachments`

| Policy / role | Access | Server configuration key |
| --- | --- | --- |
| `GatewayUser` (`User` or `Admin`) | Data Plane: inference, sessions, `POST /api/attachments`, status, embeddings, download progress | `InstantAIGate:TenantApiKey` (or `Gateway:TenantApiKey`), or the Admin key |
| `GatewayAdmin` (`Admin`) | Control Plane: load/swap/unload models, VRAM purge, queue limits, GC, force-kill, dashboard telemetry, live logs | `InstantAIGate:AdminApiKey` (or `Gateway:AdminApiKey`) |

Token delivery: `Authorization: Bearer <token>` header, or `?access_token=<token>` query parameter
(standard for WebSocket / browser SignalR negotiation). Missing or unrecognized tokens are rejected
with `401 Unauthorized`.

## 5. Data Plane API (Inference and Sessions)

Requires the `GatewayUser` policy.

### 5.1 Client-to-Server Methods (SignalR RPC)

| Method signature | Description |
| --- | --- |
| `JoinSession(string sessionId, string repoId)` | Creates or resumes a stateful session and binds it to the current `ConnectionId`. Empty `repoId` targets the primary model. |
| `LeaveSession(string sessionId)` | Soft-releases the session, clearing KV-cache and returning the native context to the model's idle pool. |
| `DestroySession(string sessionId)` | Hard-destroys the session, immediately freeing the native context slot (`SuppressPool = true`). |
| `SendPromptDelta(string sessionId, ChatMessage deltaMessage)` | Resolves any `AttachmentRefContent` from RAM, submits the delta, and streams tokens via `ReceiveTokenDelta`. Rejects `ImageFileContent` with `HubException`. |
| `CancelGeneration(string sessionId)` | Requests graceful cancellation of the active turn without destroying the session or its KV-cache. Emits terminal delta with `FinishReason = "cancelled"`. |
| `RollbackSession(string sessionId, int targetPosition)` | Truncates the KV-cache suffix `[targetPosition, PastTokens)` deterministically on both CPU and GPU/FlashAttention. |
| `ShiftSessionCache(string sessionId, int startPos, int count)` | Evicts `[startPos, startPos + count)` and shifts the remainder backward. Plain CPU KV-cache only; under FlashAttention/GPU offload the failure arrives via `ReceiveError` (`UnsupportedOperation`). |
| `DecodeSessionMessages(string sessionId, IReadOnlyList<ChatMessage> messages)` | Performs pure KV-cache prefill without sampling or generation (used by client-orchestrated `RollbackRedecode`). Resolves `AttachmentRefContent` and rejects `ImageFileContent`. |
| `Task<int> GetSessionTokenCount(string sessionId)` | Returns the current cached token count (`PastTokens`). |
| `Task<GatewayStatusDetails> GetGatewayStatus()` | Returns an immutable operational snapshot including active models. |
| `Task<NativeModelDetails> GetActiveModelDetailsAsync()` | Hardware/runtime details for the primary active model. |
| `Task<IEnumerable<NativeModelDetails>> GetLoadedModelsDetailsAsync()` | Details for all models loaded in VRAM. |
| `SubscribeToModelDownload(string repoId)` | Joins `download_{repoId}` to receive `ReceiveDownloadProgress`. |
| `UnsubscribeFromModelDownload(string repoId)` | Leaves `download_{repoId}`. |
| `Task<EmbeddingResponse> GenerateEmbeddingsAsync(string repoId, EmbeddingRequest request)` | Generates dense vectors; auto-routes when `repoId` is `""`. Throws `HubException` on error or context overflow. |
| `Task<int> GetEmbeddingDimensionAsync(string repoId)` | Queries `n_embd`; auto-routes when `repoId` is `""`. |

### 5.2 Server-to-Client Events (SignalR Push)

| Event signature | Description |
| --- | --- |
| `ReceiveTokenDelta(SessionTokenDelta delta)` | Streamed text delta or completion marker (`IsDone = true`, `FinishReason`: `"stop"`, `"length"`, `"cancelled"`, `"repetition_loop"`). |
| `ReceiveContextOverflow(ContextOverflowReport report)` | Emitted when `PastTokens + IncomingTokens + ReservedTokens > ContextSize`. |
| `ReceiveError(GatewayErrorEnvelope error)` | Session-addressed operational error carrying `SessionId`, deterministic `GatewayErrorCode`, and diagnostic `Message`. |
| `ReceiveSessionClosed(string sessionId)` | Confirmation that `LeaveSession` or `DestroySession` completed. |
| `ReceiveDownloadProgress(DownloadProgress progress)` | Real-time download progress (requires subscription or Admin role). |
| `ReceiveGatewayStatus(GatewayStatusDetails status)` | Sent on connection and pushed on gateway state transitions. |
| `ReceiveQueuePosition(int position)` | Optional queue wait position notification. |

### 5.3 HTTP Claim-Check Attachment Staging (`POST /api/attachments`)

Stages binary attachments strictly in **server RAM** (zero disk writes, compatible with Incognito /
RAM-Only policies) and returns a short-lived `AttachmentId` for `AttachmentRefContent`.

- **Authentication:** `Authorization: Bearer <token>` (`GatewayUser` policy).
- **Accepted Content Types:**
  - **Raw binary stream (recommended):** `image/jpeg`, `image/png`, `application/octet-stream`, etc.
  - **Streaming `multipart/form-data`:** file section named `file` / `attachment` or with a `filename` parameter (parsed via `MultipartReader` directly into bounded RAM without ASP.NET Core temporary disk files).
- **Response (`201 Created`, `Cache-Control: no-store`):**

```json
{
  "attachmentId": "9f86d081884c7d659a2feaa0c55ad015",
  "byteLength": 245760,
  "mediaType": "image/jpeg",
  "expiresAtUtc": "2026-12-12T15:03:00Z"
}
```

- **Error Status Codes:**
  - `400 Bad Request` — empty payload, malformed `Content-Type`, or missing multipart file section.
  - `401 Unauthorized` — missing or invalid API key.
  - `413 Payload Too Large` — payload exceeds `InstantAIGate:Attachments:MaxAttachmentBytes`.
  - `507 Insufficient Storage` — aggregate RAM pool (`MaxTotalPoolBytes`) is full even after purging expired entries.

## 6. Control Plane API (Administration)

Requires the `GatewayAdmin` policy. The SDK wraps only the read-only observation subset through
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

## 7. Data Contracts, Claim-Check Attachments and Payload Limits

### 7.1 Inbound SignalR Message Size Limit vs. Claim-Check

SignalR's default inbound cap is 32 KB (`32768` bytes). `InstantAIGate:Gateway:MaximumReceiveMessageBytes`
(backed by `GatewayTransportOptions`) is clamped to `[32768, 16777216]` bytes (the shipped
`appsettings.json` sets `2097152` / 2 MiB as a convenient fallback for small inline `image_base64`
messages).

For real multimodal payloads (photos, multi-image prompts, high-res screenshots), prefer the
**HTTP Claim-Check** workflow (`POST /api/attachments` -> `AttachmentRefContent`) to eliminate
+33% Base64 inflation, LOH pressure, and WebSocket Head-of-Line blocking.

### 7.2 `ChatMessage` and Polymorphic `MessageContent`

Passed to `SendPromptDelta` and `DecodeSessionMessages`. The type discriminator property is `"type"`:

```json
{
  "role": "user",
  "parts": [
    { "type": "attachment_ref", "attachmentId": "9f86d081884c7d659a2feaa0c55ad015", "mediaType": "image/jpeg" },
    { "type": "image_base64", "base64": "<base64-or-data-uri>", "mediaType": "image/png" },
    { "type": "image_url", "url": "https://example.com/image.jpg" },
    { "type": "text", "text": "What is in these images?" }
  ]
}
```

Supported discriminators: `text`, `attachment_ref`, `image_base64`, `image_url`, `image_file`.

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

On completion the server sends `content: ""`, `isDone: true`, and `finishReason` (`"stop"`,
`"length"`, `"cancelled"`, or `"repetition_loop"`).

### 7.4 `GatewayErrorEnvelope` and `GatewayErrorCode`

```json
{
  "sessionId": "my-service-8f3c...",
  "code": 10,
  "message": "Attachment '9f86...' was not found, was already consumed, or expired."
}
```

`GatewayErrorCode`: `0 = Unknown`, `1 = ModelNotReady`, `2 = ModelNotLoaded`,
`3 = SessionNotFound`, `4 = ContextOverflow`, `5 = QueueFull`, `6 = UnsupportedOperation`,
`7 = InvalidArgument`, `8 = InferenceFailed`, `9 = SessionMutationFailed`,
`10 = AttachmentNotFound`.

### 7.5 `EmbeddingRequest` and `EmbeddingResponse`

```json
// Request
{ "text": "String to embed", "normalize": true, "maxTokens": null }

// Response
{ "embedding": [0.012, -0.045], "tokenCount": 4, "embeddingDimension": 1024 }
```

### 7.6 `ContextOverflowReport`

```json
{
  "sessionId": "my-service-8f3c...",
  "pastTokens": 4000,
  "incomingTokens": 150,
  "reservedTokens": 256,
  "contextSize": 4096
}
```

## 8. Gateway Status and Telemetry

`GatewayOperationalStatus`: `0 = Uninitialized`, `1 = ModelDownloading`, `2 = ModelLoading`,
`3 = Ready`, `4 = Faulted`.

Anonymous HTTP health probes:

- `GET /health/live` — liveness (`200 OK` while the host runs).
- `GET /health/ready` — readiness via `ModelReadyHealthCheck` (`200 OK` when a model is loaded and
  ready; `503 Service Unavailable` while downloading, loading, uninitialized, or faulted).

## 9. Session Lifecycle and Network Resilience

- **Connection binding.** `JoinSession(sessionId, repoId)` binds the session to the current
  `ConnectionId`.
- **Disconnect grace period.** On disconnect the server arms a grace timer
  (`DisconnectGracePeriodSeconds`, default `30` s). The native KV-cache stays intact in VRAM.
- **Reconnection.** After reconnecting with a new `ConnectionId`, raw clients must re-invoke
  `JoinSession` for every active session to cancel eviction and preserve `PastTokens`.
- **Idle eviction.** Sessions idle beyond `IdleTimeoutMinutes` (default `3` min) are synchronized
  against the execution gate and returned to the model's context pool.

SDK behavior: session-retaining strategies perform re-join automatically **and verify** the
retained token count, throwing `GatewaySessionLostException` on eviction.

## 10. Error Handling and Mitigations

### 10.1 Context Overflow

- **Trim:** `IChatContextSurgery.TrimAsync` automatically chooses `ShiftSessionCache` on plain CPU
  profiles and `RollbackSession` + `DecodeSessionMessages` (`RollbackRedecode`) on FlashAttention
  or GPU-offload profiles.
- **Compact / Nuke:** `CompactAsync` distills history through Map-Reduce; `NukeAsync` resets the
  session to `0` tokens.

### 10.2 Expired or Missing Claim-Check Attachments

If an attachment exceeds `DefaultTtlSeconds` or was already consumed (`ConsumeOnRead = true`),
`SendPromptDelta` or `DecodeSessionMessages` emits `GatewayErrorEnvelope` with
`GatewayErrorCode.AttachmentNotFound` (`10`), surfaced in the SDK as
`GatewayOperationException { ErrorCode: GatewayErrorCode.AttachmentNotFound }`. Re-upload the
attachment via `IGatewayAttachmentClient.UploadAsync` and retry the turn.

### 10.3 Degenerate Repetition Loops

`LlamaInference` monitors generated tokens with `RepetitionGuard` (24-token n-gram window, maximum
6 recurrences). On detection, generation stops cleanly and emits `IsDone = true` with
`FinishReason = "repetition_loop"`.

### 10.4 HTTP Middleware Errors

- `400 Bad Request` — malformed or empty `POST /api/attachments` payload.
- `401 Unauthorized` — missing or invalid Bearer / `access_token` API key.
- `413 Payload Too Large` — attachment exceeds `MaxAttachmentBytes`.
- `429 Too Many Requests` — inference queue capacity reached (`QueueFullException`).
- `503 Service Unavailable` — target model draining/unloading or inactive, or `/health/ready` not yet healthy.
- `504 Gateway Timeout` — timed out waiting for an inference execution slot.
- `507 Insufficient Storage` — RAM attachment pool (`MaxTotalPoolBytes`) is at capacity.

## 11. Raw SignalR C# Example (Custom or Control Plane)

```csharp
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Exceptions;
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

connection.On<GatewayErrorEnvelope>("ReceiveError", envelope =>
    tcs.TrySetException(GatewayOperationException.FromEnvelope(envelope)));

await connection.StartAsync();

string sessionId = $"custom-{Guid.NewGuid():N}";
await connection.InvokeAsync("JoinSession", sessionId, "");
await connection.InvokeAsync("SendPromptDelta", sessionId, new ChatMessage("user", "Hello!"));
await tcs.Task;

await connection.InvokeAsync("LeaveSession", sessionId);
await connection.StopAsync();
```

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
      "MaximumReceiveMessageBytes": 2097152,
      "MaximumParallelInvocationsPerClient": 8,
      "EnableDetailedErrors": true
    },
    "Attachments": {
      "MaxAttachmentBytes": 16777216,
      "MaxTotalPoolBytes": 134217728,
      "DefaultTtlSeconds": 180,
      "CleanupIntervalSeconds": 30,
      "ConsumeOnRead": true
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
        "ContextSize": 16384,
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

- `Gateway:MaximumReceiveMessageBytes` — effective inbound SignalR limit, clamped to `[32768, 16777216]` bytes.
- `Gateway:MaximumParallelInvocationsPerClient` — concurrent SignalR RPCs per connection, clamped to `[2, 64]` so `CancelGeneration` never queues behind `SendPromptDelta`.
- `Attachments:*` — controls the strictly RAM-only Claim-Check staging pool (`MaxAttachmentBytes` default 16 MiB, `MaxTotalPoolBytes` default 128 MiB, `DefaultTtlSeconds` default 180 s, `CleanupIntervalSeconds` default 30 s, `ConsumeOnRead` default `true`).