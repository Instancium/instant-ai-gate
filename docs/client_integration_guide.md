# InstantAIGate — Client Integration Guide

**Version:** 1.6.2 (Multi-Model Runtime & Official .NET SDK)  
**Target Audience:** Backend and frontend developers integrating client applications with the InstantAIGate Gateway via the official .NET SDK (`InstantAIGate.Client`) or raw SignalR clients.

This document covers the architecture, official .NET SDK, raw SignalR wire protocol, data contracts, payload limits, error handling, and server configuration parameters affecting client integrations.

---

## Table of Contents
1. [Choosing an Integration Path (.NET SDK vs. Raw SignalR)](#1-choosing-an-integration-path-net-sdk-vs-raw-signalr)
2. [Official .NET SDK (`InstantAIGate.Client`)](#2-official-net-sdk-instantaigateclient)
3. [Multi-Model Client Architecture](#3-multi-model-client-architecture)
4. [Authentication & Connection](#4-authentication--connection)
5. [Data Plane API (Inference & Sessions)](#5-data-plane-api-inference--sessions)
6. [Control Plane API (Administration)](#6-control-plane-api-administration)
7. [Data Contracts (DTOs) & Payload Size Limits](#7-data-contracts-dtos--payload-size-limits)
8. [Gateway Status & Telemetry](#8-gateway-status--telemetry)
9. [Session Lifecycle & Network Resilience](#9-session-lifecycle--network-resilience)
10. [Error Handling & Mitigations](#10-error-handling--mitigations)
11. [Raw SignalR C# Example (Custom / Control Plane)](#11-raw-signalr-c-example-custom--control-plane)
12. [Server Configuration Reference](#12-server-configuration-reference)

---

## 1. Choosing an Integration Path (.NET SDK vs. Raw SignalR)

InstantAIGate ships two complementary NuGet packages for .NET 10 consumers, while remaining fully accessible to any SignalR-capable language (TypeScript/JavaScript, Python, Go, Rust, Java):

| Integration Approach | Package / Transport | Best Fit |
| --- | --- | --- |
| **Official .NET SDK (Recommended)** | `InstantAIGate.Client` (depends on `InstantAIGate.Core`) | Production .NET services needing Data Plane chat streaming, multimodal prompts, embeddings, read-only telemetry, KV-cache lifecycle strategies, and checkpointed Map-Reduce without writing SignalR boilerplate. |
| **Contracts Only (.NET)** | `InstantAIGate.Core` + `Microsoft.AspNetCore.SignalR.Client` | Custom transport wrappers or administrative Control Plane tooling (`IGatewayHubAdmin`). |
| **Non-.NET Clients** | Official SignalR client for target language | Web/Node.js, Python, Go, or Rust clients talking directly to `/hub/gateway` using the JSON wire contracts in Sections 5–7. |

---

## 2. Official .NET SDK (`InstantAIGate.Client`)

Install the SDK package:

```bash
dotnet add package InstantAIGate.Client
```

### 2.1 Dependency Injection Registration

`AddInstantAIGateClient` validates `GatewayOptions` at startup (`PostConfigure`) and registers the shared SignalR connection and all capability-segregated clients as singletons so consumers share a single authenticated hub transport:

```csharp
using InstantAIGate.Client.Configuration;
using InstantAIGate.Client.DependencyInjection;

builder.Services.AddInstantAIGateClient(options =>
{
    options.BaseUrl = "http://localhost:5000";
    options.HubPath = "/hub/gateway";            // Default
    options.ApiKey = builder.Configuration["Gateway:ApiKey"]!;
    options.ClientId = "my-service";             // Prefix for generated session IDs
    options.LlmRepoId = "";                      // Empty = gateway's primary generative model
    options.EmbeddingRepoId = "";                // Empty = auto-routed embedding model
    options.ExpectedEmbeddingDimension = 1024;   // Optional fail-fast vector width guard
    options.ContextPolicy = ChatContextPolicy.Stateless;
});
```

Registered services:
- `IGatewayConnection` — shared, thread-safe, lazy `HubConnection` manager with Bearer auth, automatic reconnect backoff (`ReconnectDelays`), and `EnsureReadyAsync` readiness gating.
- `IChatClientFactory` — creates `IChatClient` instances backed by a `ChatContextPolicy` or a custom `IChatContextStrategy`.
- `IChatMapReduceClient` — executes checkpointed Map-Reduce pipelines over a pinned KV-cache prefix.
- `IGatewayEmbeddingClient` — generates single/batch embeddings with lazy dimension validation.
- `IGatewayTelemetryClient` — read-only Data Plane inspection (`GetGatewayStatusAsync`, `GetActiveModelDetailsAsync`, `GetLoadedModelsDetailsAsync`, `GetSessionTokenCountAsync`).

### 2.2 Chat Completion & Streaming (`IChatClient`)

Use `IChatClientFactory` to select the KV-cache lifecycle policy explicitly, and always dispose the client with `await using` so retained server sessions are released cleanly.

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
var imageBytes = await File.ReadAllBytesAsync("diagram.png", ct);
var multimodal = new ChatMessage("user", new MessageContent[]
{
    new ImageBase64Content(Convert.ToBase64String(imageBytes), "image/png"),
    new TextContent("Describe the architecture shown in this diagram.")
});
string analysis = await chat.CompleteAsync(multimodal, ct);
```

`ChatClientExtensions` provides both plain-string overloads and pull-based `IAsyncEnumerable<string> StreamAsync(...)` adapters on top of `IChatClient`.

### 2.3 Pluggable KV-Cache Context Strategies (`IChatContextStrategy`)

| Strategy | Lifecycle Behavior | When to Use |
| --- | --- | --- |
| `StatelessChatContextStrategy` (`ChatContextPolicy.Stateless`) | `JoinSession` before each turn → `DestroySession` immediately after. | Independent single-shot prompts and batch jobs with zero cross-request state retention. |
| `ConversationalChatContextStrategy` (`ChatContextPolicy.Conversational`) | `JoinSession` once on first turn → retains KV-cache across turns → `LeaveSession` on disposal. | Multi-turn interactive chat without re-evaluating dialogue history. |
| `CheckpointedChatContextStrategy` | First turn warms up and pins the prefix (`GetSessionTokenCount`). Every subsequent turn rolls back to the pinned token position (`RollbackSession`) and **verifies** exact token count equality. Reconnect-aware; throws `GatewaySessionLostException` if prefix integrity cannot be guaranteed; `DestroySession` on disposal. | Fan-out workloads (Map-Reduce, document batch review) sharing a heavy system prefix across isolated queries. |

You can also implement `IChatContextStrategy` directly (`PrepareTurnAsync`, `SealTurnAsync`, `CloseAsync`) and pass it to `chatFactory.Create(customStrategy)`.

### 2.4 Checkpointed Map-Reduce (`IChatMapReduceClient`)

`IChatMapReduceClient` automates warm-up, per-chunk evaluation with KV-cache rollback, hierarchical tree reduction, streaming final synthesis, and automatic recovery if the gateway session is lost mid-pipeline (recreating the session and re-warming the prefix while keeping already collected chunk summaries):

```csharp
using InstantAIGate.Client.Chat;
using InstantAIGate.Core.Dtos.Inference;

var request = new ChatMapReduceRequest
{
    WarmupMessage = new ChatMessage("system", "You are a Principal Software Architect reviewing code diffs."),
    MapMessages = chunks.Select(c => new ChatMessage("user", $"Summarize architectural changes:\n{c}")).ToList(),
    FinalPromptFactory = aggregated => new ChatMessage("user", $"Write concise release notes from these notes:\n- {aggregated}"),
    MaxAggregatedChars = 6000,   // Triggers hierarchical tree reduction when exceeded
    ReduceGroupSize = 3,         // Number of summaries compressed per intermediate turn
    MaxTurnAttempts = 2,         // Retries recoverable session loss without duplicating streamed tokens
    Progress = new Progress<MapReduceProgress>(p =>
        Console.WriteLine($"[{p.Phase}] {p.Completed}/{p.Total}: {p.Message}"))
};

await foreach (string token in mapReduceClient.StreamAsync(request, ct))
{
    Console.Write(token);
}
```

### 2.5 Embeddings (`IGatewayEmbeddingClient`)

```csharp
using InstantAIGate.Client.Embeddings;

int dim = await embeddingClient.GetDimensionAsync(ct);
var single = await embeddingClient.EmbedAsync("Deterministic KV-cache management", normalize: true, cancellationToken: ct);
var batch = await embeddingClient.EmbedBatchAsync(["chunk 1", "chunk 2"], normalize: true, cancellationToken: ct);
```

When `GatewayOptions.ExpectedEmbeddingDimension` is configured, `GatewayEmbeddingClient` validates both the server model dimension (lazily once) and every returned `EmbeddingResponse.EmbeddingDimension`, throwing `InvalidOperationException` on mismatch before corrupting downstream vector stores.

### 2.6 Read-Only Data Plane Telemetry (`IGatewayTelemetryClient`)

```csharp
var status = await telemetryClient.GetGatewayStatusAsync(ct);
var loadedModels = await telemetryClient.GetLoadedModelsDetailsAsync(ct);
var activeModel = await telemetryClient.GetActiveModelDetailsAsync(ct);
int cachedTokens = await telemetryClient.GetSessionTokenCountAsync(chat.SessionId, ct);
```

---

## 3. Multi-Model Client Architecture

InstantAIGate hosts multiple models concurrently in the VRAM pool (e.g., a primary `LLM`/`VLM` model alongside a dedicated `Embedding` model):

### 3.1 Isolated Per-Model Context Pools
Every loaded model (`repoId`) maintains its own isolated context pool (`MaxContexts`), lease counter, and semaphore. High-throughput embedding requests never starve generative chat context slots.

### 3.2 Primary Model vs. Active Model Pool
- **Primary Generative Model (`ActiveModelId`):** The gateway tracks a primary non-embedding generative model.
- **Loaded Model Pool (`ActiveModelIds`):** All loaded and ready models are exposed in `GatewayStatusDetails.ActiveModelIds`.
- **Runtime Introspection:** Query `GetLoadedModelsDetailsAsync` to inspect `ContextSize`, `GpuLayers`, `TotalLayers`, `EmbeddingDimension`, `IsEmbedding`, and `ModelWeightsBytes`.

### 3.3 Per-Session Model Binding
- Each stateful chat session (`sessionId`) is bound to a specific `repoId` via `JoinSession(sessionId, repoId)`.
- Passing `""` routes to the primary generative model (`ActiveModelId`).
- A single SignalR connection can multiplex multiple concurrent sessions bound to different models.
- Native KV-caches cannot be shared across different model weights. Switching models requires closing the old session (`LeaveSession` / `DestroySession`) and starting a new session for the target `repoId`.

### 3.4 Zero-Config Embedding Auto-Routing
Embedding calls (`GenerateEmbeddingsAsync`, `GetEmbeddingDimensionAsync`) are **stateless**. Through `EmbeddingModelResolver`:
- Passing `""` automatically routes to the loaded dedicated embedding model (`Embeddings == true` or `ModelType.Embedding`).
- Passing a chat model's `repoId` automatically redirects to the dedicated embedding model if one is loaded.
- Passing an explicit embedding `repoId` targets that exact model.

---

## 4. Authentication & Connection

All gateway endpoints — except HTTP health probes (`/health/*`) and Dashboard static assets (`GET`/`HEAD` on `/`, `/index.html`, `/_framework*`, `/css*`, `/favicon.*`) — require a configured API key validated in constant time by `ApiKeyAuthMiddleware`. Both Data Plane and Control Plane share the same SignalR endpoint, enforced via Role-Based Access Control (RBAC).

**Hub URL:** `http(s)://<server>:<port>/hub/gateway` (SignalR negotiates WebSockets automatically)

| Policy / Role | Access | Server Configuration Key |
| --- | --- | --- |
| `GatewayUser` (`User` or `Admin`) | Data Plane (inference, sessions, status, embeddings, download progress) | `InstantAIGate:TenantApiKey` (or `Gateway:TenantApiKey`), or the Admin key |
| `GatewayAdmin` (`Admin`) | Control Plane (load/swap/unload models, VRAM purge, queue limits, GC, force-kill, dashboard telemetry, live logs) | `InstantAIGate:AdminApiKey` (or `Gateway:AdminApiKey`) |

**Token Delivery Methods:**
- **HTTP Header:** `Authorization: Bearer <token>`
- **Query Parameter:** `?access_token=<token>` (standard for WebSocket / browser SignalR negotiation)

Missing or unrecognized tokens are rejected with `401 Unauthorized`.

---

## 5. Data Plane API (Inference & Sessions)
*Requires `GatewayUser` policy.*

### 5.1 Client-to-Server Methods (RPC)

| Method Signature | Description |
| --- | --- |
| `JoinSession(string sessionId, string repoId)` | Creates or resumes a stateful chat session and binds it to the current SignalR `ConnectionId`. Empty `repoId` targets the primary model. |
| `LeaveSession(string sessionId)` | Soft-releases the session, clearing KV-cache and returning the native context to the model's idle pool. |
| `DestroySession(string sessionId)` | Hard-destroys the session, immediately freeing the native context slot from VRAM (`SuppressPool = true`). |
| `SendPromptDelta(string sessionId, ChatMessage deltaMessage)` | Submits a multimodal or text delta and streams tokens via `ReceiveTokenDelta`. Rejects `ImageFileContent` with `HubException`. |
| `RollbackSession(string sessionId, int targetPosition)` | Truncates KV-cache suffix `[targetPosition, PastTokens)` deterministically (supported on both CPU and GPU/FlashAttention). |
| `ShiftSessionCache(string sessionId, int startPos, int count)` | Evicts `[startPos, startPos + count)` and shifts remaining KV-cache backward. Plain CPU KV-cache only; reports an error via `ReceiveError` under FlashAttention/GPU offload. |
| `Task<int> GetSessionTokenCount(string sessionId)` | Returns the current cached token count (`PastTokens`). |
| `Task<GatewayStatusDetails> GetGatewayStatus()` | Returns an immutable snapshot of operational state and active models. |
| `Task<NativeModelDetails> GetActiveModelDetailsAsync()` | Returns hardware/runtime details for the primary active model. |
| `Task<IEnumerable<NativeModelDetails>> GetLoadedModelsDetailsAsync()` | Returns details for all models currently loaded in VRAM. |
| `SubscribeToModelDownload(string repoId)` | Joins `download_{repoId}` to receive `ReceiveDownloadProgress`. |
| `UnsubscribeFromModelDownload(string repoId)` | Leaves `download_{repoId}`. |
| `Task<EmbeddingResponse> GenerateEmbeddingsAsync(string repoId, EmbeddingRequest request)` | Generates dense semantic vectors; auto-routes if `repoId` is `""`. Throws `HubException` on error or context overflow. |
| `Task<int> GetEmbeddingDimensionAsync(string repoId)` | Queries `n_embd` vector dimension; auto-routes if `repoId` is `""`. |

### 5.2 Server-to-Client Events (Push)

| Event Signature | Description |
| --- | --- |
| `ReceiveTokenDelta(SessionTokenDelta delta)` | Streamed text delta or completion marker (`IsDone = true`, `FinishReason = "stop"`). |
| `ReceiveContextOverflow(ContextOverflowReport report)` | Emitted when `PastTokens + IncomingTokens + ReservedTokens > ContextSize`. |
| `ReceiveError(string error)` | Operational failure reported for `JoinSession`, `SendPromptDelta`, `RollbackSession`, or `ShiftSessionCache`. |
| `ReceiveSessionClosed(string sessionId)` | Confirmation that `LeaveSession` or `DestroySession` completed. |
| `ReceiveDownloadProgress(DownloadProgress progress)` | Real-time model download progress (requires subscription or Admin role). |
| `ReceiveGatewayStatus(GatewayStatusDetails status)` | Sent on connection and throttled/pushed when gateway state changes. |
| `ReceiveQueuePosition(int position)` | Optional queue wait position notification. |

> **Protocol Note on Error Delivery:** `JoinSession`, `RollbackSession`, and `ShiftSessionCache` report domain failures via the `ReceiveError` push callback rather than faulting the RPC task. Custom clients performing checkpointed workflows should verify post-mutation state with `GetSessionTokenCount` (handled automatically by `CheckpointedChatContextStrategy` in `InstantAIGate.Client`).

---

## 6. Control Plane API (Administration)
*Requires `GatewayAdmin` policy.*

### 6.1 Client-to-Server Methods (RPC)

| Method Signature | Description |
| --- | --- |
| `LoadModelAsync(string repoId, string? profileName)` | Loads a model into the VRAM pool alongside existing models. Embedding models are auto-routed to the `Embedding` profile via `HardwareProfilePolicy`. |
| `SwapModelAsync(string repoId, string? profileName)` | Type-scoped hot-swap: drains and unloads existing models of the same `ModelType`, then loads the new model. |
| `UnloadModelAsync(string repoId)` | Gracefully drains active context leases (15 s ceiling) and unloads the model from VRAM. |
| `DownloadModelAsync(string repoId)` | Enqueues a background download job from `config/model_catalog.json`. |
| `PurgeIdleContextsAsync(string repoId)` | Frees pooled idle contexts for `repoId` (or all loaded models when `""`). |
| `SetQueueLimitAsync(int limit)` | Dynamically updates the request queue concurrency limit (`limit > 0`). |
| `TriggerGarbageCollectionAsync()` | Forces managed LOH/SOH garbage collection on the server. |
| `ForceKillSessionAsync(string sessionId)` | Immediately destroys a session and releases its native VRAM slot. |
| `Task<IEnumerable<ModelRegistryStatus>> GetModelsAsync()` | Returns registry status for all loaded models. |
| `Task<InferenceMetrics> GetQueueMetricsAsync()` | Returns active leases, pending requests, and `MaxQueueSize`. |
| `Task<DashboardTelemetrySnapshot> GetDashboardSnapshotAsync()` | Returns a full point-in-time snapshot (hardware, models, sessions, queue, status). |
| `SubscribeToDashboardTelemetry()` | Subscribes to 1 Hz `ReceiveDashboardTelemetry` broadcasts (sends an immediate snapshot). |
| `UnsubscribeFromDashboardTelemetry()` | Unsubscribes from dashboard telemetry broadcasts. |
| `Task<IReadOnlyList<SessionTelemetryDto>> GetActiveSessionsAsync()` | Returns live telemetry for all active and grace-period sessions. |

### 6.2 Server-to-Client Events (Push)

| Event Signature | Description |
| --- | --- |
| `ReceiveLog(string level, string category, string msg)` | Live server and intercepted native (`llama.cpp` / `mtmd`) logs (`AdminGroupName`). |
| `ReceiveMetrics(InferenceMetrics metrics, object details)` | Reactive updates pushed whenever leases, queue depth, or loaded models change. |
| `ReceiveDashboardTelemetry(DashboardTelemetrySnapshot snap)` | 1 Hz comprehensive telemetry snapshot (requires `SubscribeToDashboardTelemetry`). |

---

## 7. Data Contracts (DTOs) & Payload Size Limits

### 7.1 Inbound SignalR Message Size Limit
SignalR's default inbound message cap is **32 KB (`32768` bytes)**, which is sufficient for text prompts but too small for inline `image_base64` payloads.

InstantAIGate exposes `InstantAIGate:Gateway:MaximumReceiveMessageBytes` in `appsettings.json` (backed by `GatewayTransportOptions`):
- **Default & Floor:** `32768` bytes (32 KB). Values `<= 0` use the default; values below 32 KB are raised to the floor.
- **Hard Ceiling:** `16777216` bytes (**16 MiB**). Values above 16 MiB are clamped to preserve server memory protection.
- **Recommendation for VLM Base64 Uploads:** Set `MaximumReceiveMessageBytes` to `4194304` (4 MiB) or up to `16777216` (16 MiB), or pass `ImageUrlContent` so the server fetches and caches the asset via `MemoryAssetManager`.

### 7.2 `ChatMessage` & Polymorphic `MessageContent`
Passed to `SendPromptDelta`. Type discriminator property is `"type"`:

```json
{
  "role": "user",
  "parts": [
    { "type": "image_base64", "base64": "<base64-or-data-uri>", "mediaType": "image/png" },
    { "type": "image_url", "url": "[https://example.com/image.jpg](https://example.com/image.jpg)" },
    { "type": "text", "text": "What is in these images?" }
  ]
}
```

- Supported discriminators: `text`, `image_base64`, `image_url`, `image_file`.
- **Security Restriction:** `image_file` is permitted **only** on the local in-process plane (`InstantAIGate.Cli`). Remote SignalR clients sending `image_file` are rejected with a `HubException`.

### 7.3 `SessionTokenDelta`
```json
{
  "sessionId": "my-service-8f3c...",
  "content": "Hello",
  "isDone": false,
  "finishReason": null
}
```
When generation finishes, the server sends `content: ""`, `isDone: true`, and `finishReason: "stop"`.

### 7.4 `EmbeddingRequest` & `EmbeddingResponse`
```json
// Request
{
  "text": "String to embed",
  "normalize": true,
  "maxTokens": null
}

// Response
{
  "embedding": [0.012, -0.045],
  "tokenCount": 4,
  "embeddingDimension": 1024
}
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
`ContextOverflowReport` is a primitive-only projection of `ContextOverflowException` (because `System.Exception` cannot be serialized by `System.Text.Json`). Call `report.ToException()` in .NET clients to reconstruct `ContextOverflowException`.

---

## 8. Gateway Status & Telemetry

### `GatewayOperationalStatus` Enum
`0 = Uninitialized`, `1 = ModelDownloading`, `2 = ModelLoading`, `3 = Ready`, `4 = Faulted`

### `GatewayStatusDetails`
```json
{
  "status": 3,
  "activeModelId": "qwen3-4b-instruct",
  "activeModelIds": [
    "qwen3-4b-instruct",
    "qwen3-embedding-0.6b"
  ],
  "stageDescription": "Gateway ready. Primary chat model: 'qwen3-4b-instruct' (2 model(s) loaded).",
  "progressPercentage": 100.0,
  "downloadedBytes": 0,
  "totalBytes": 0,
  "bytesPerSecond": 0.0,
  "errorMessage": null,
  "timestamp": "2026-12-02T08:00:00Z"
}
```

### HTTP Health Probes (Anonymous)
- `GET /health/live` — liveness probe (`200 OK` while the host is running).
- `GET /health/ready` — readiness probe backed by `ModelReadyHealthCheck` (`200 OK` when at least one model is loaded and ready; `503 Service Unavailable` while downloading, loading, uninitialized, or faulted).

---

## 9. Session Lifecycle & Network Resilience

InstantAIGate uses a connection-bound session architecture with a **Disconnect Grace Period**:

1. **Connection Binding:** `JoinSession(sessionId, repoId)` binds the session to the current SignalR `ConnectionId`.
2. **Disconnect Grace Period:** On disconnect, the server arms a grace timer (`DisconnectGracePeriodSeconds`, default `30` s). The native KV-cache stays intact in VRAM.
3. **Reconnection:** After reconnecting with a new `ConnectionId`, raw SignalR clients must re-invoke `JoinSession(sessionId, repoId)` for every active session to cancel eviction and preserve `PastTokens`.
4. **Idle Eviction:** Sessions idle longer than `IdleTimeoutMinutes` (default `3` min) are synchronized against `ExecutionGate` and returned to the model's context pool.

**TypeScript/JavaScript Reconnection Example:**
```typescript
const activeSessions = new Map<string, string>(); // sessionId -> repoId

connection.onreconnected(async () => {
    for (const [sessionId, repoId] of activeSessions.entries()) {
        await connection.invoke("JoinSession", sessionId, repoId);
    }
});
```

---

## 10. Error Handling & Mitigations

### 10.1 Context Overflow (`ReceiveContextOverflow` / `ContextOverflowException`)
1. **Preferred (CPU & GPU/FlashAttention):** Call `RollbackSession(sessionId, targetPosition)` to truncate back to a known checkpoint (e.g., end of system prefix).
2. **CPU-Only Sliding Window:** If `FlashAttention` is `false` and GPU offload is disabled, `ShiftSessionCache(sessionId, startPos, count)` can excise older turns while preserving the system prefix.
3. **Reset:** Call `DestroySession(sessionId)` and start a new session.

### 10.2 Degenerate Repetition Loops
`LlamaInference` monitors generated tokens with `RepetitionGuard` (24-token n-gram window, max 6 recurrences). If a loop is detected, generation stops cleanly and appends `\n[generation stopped: repetitive loop detected]` before emitting `IsDone = true`.

### 10.3 HTTP Middleware Errors
- `401 Unauthorized` — missing or invalid Bearer / `access_token` API key.
- `429 Too Many Requests` — inference request queue capacity reached (`QueueFullException`).
- `503 Service Unavailable` — target model is draining/unloading or inactive, or `/health/ready` is not yet healthy.
- `504 Gateway Timeout` — timed out waiting for an inference execution slot.

---

## 11. Raw SignalR C# Example (Custom / Control Plane)

For standard .NET Data Plane workloads, prefer `InstantAIGate.Client` (Section 2). Use raw `HubConnection` with `InstantAIGate.Core` when building custom transports or Control Plane admin tools:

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

// 1. Embeddings (auto-routed to loaded embedding model)
var emb = await connection.InvokeAsync<EmbeddingResponse>(
    "GenerateEmbeddingsAsync", "", new EmbeddingRequest("Search query", Normalize: true));
Console.WriteLine($"Vector dimension: {emb.EmbeddingDimension}");

// 2. Stateful chat session (auto-routed to primary generative model)
string sessionId = $"custom-{Guid.NewGuid():N}";
await connection.InvokeAsync("JoinSession", sessionId, "");
await connection.InvokeAsync("SendPromptDelta", sessionId, new ChatMessage("user", "Hello!"));
await tcs.Task;

// 3. Cleanup
await connection.InvokeAsync("LeaveSession", sessionId);
await connection.StopAsync();
```

---

## 12. Server Configuration Reference

Key `src/InstantAIGate.Server/appsettings.json` settings influencing client behavior:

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

- **`Gateway:MaximumReceiveMessageBytes`:** Effective inbound SignalR message limit, clamped to `[32768, 16777216]` bytes (32 KB – 16 MiB). Increase this value when sending `image_base64` payloads over SignalR.
- **`Gateway:EnableDetailedErrors`:** Defaults to `true` so RPC failure causes propagate cleanly to clients and the Dashboard operation journal.
- **`HardwareProfiles:*:FlashAttention`:** When `true` (or when GPU layers are offloaded), `ShiftSessionCache` is rejected by the native guard (`llama_memory_can_shift == false`); clients must use `RollbackSession`.