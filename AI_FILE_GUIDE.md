# AI File Guide — InstantAIGate Architecture Map

**Document Version:** 1.9 (Multi-Model Runtime, Wave 2 Wire Contract, Claim-Check Attachments & Official SDK)
**Last Updated:** Reflects codebase state (`v1.9.0`) with concurrent multi-model VRAM pool management, automatic embedding model routing (`EmbeddingModelResolver`), hardware profile policy (`HardwareProfilePolicy`), graceful generation cancellation (`CancelGeneration`), session-addressed error envelopes (`GatewayErrorEnvelope` / `GatewayErrorCode`), pure prefill (`DecodeSessionMessages`), strictly RAM-only HTTP Claim-Check binary staging (`POST /api/attachments`), the `InstantAIGate.Client` SDK, and the optional `InstantAIGate.Client.Imaging` extension.

This file describes the key modules of the repository. Use it as a navigation map when analyzing or generating code.

---

## Server Entry Point
**File:** `src/InstantAIGate.Server/Program.cs`
**Role:** ASP.NET Core 10 application entry point. Registers the DI container, middleware, SignalR hub, Claim-Check HTTP endpoints, hosted services, Blazor WASM dashboard hosting, and health checks.

**Key Dependencies:**
* `InstantAIGate.Native.DependencyInjection.ServiceCollectionExtensions` — registers the native inference stack (`BackendFacade`, `LlamaInference`, `ModelProvider`, `ModelManager`, `EmbeddingModelResolver`, `SessionInferenceManager`).
* `InstantAIGate.SSR.DependencyInjection.ServiceCollectionExtensions` — registers the model downloader and catalog service.
* `InstantAIGate.Server.Configuration.GatewayTransportOptions` — configures SignalR `MaximumReceiveMessageBytes` (`[32 KB, 16 MiB]`), `MaximumParallelInvocationsPerClient` (`[2, 64]`), and `EnableDetailedErrors`.
* `InstantAIGate.Server.Configuration.AttachmentStorageOptions` — configures RAM-only Claim-Check staging (`MaxAttachmentBytes`, `MaxTotalPoolBytes`, `DefaultTtlSeconds`, `CleanupIntervalSeconds`, `ConsumeOnRead`).
* `InstantAIGate.Server.Services.Attachments.*` — `InMemoryAttachmentStore`, `AttachmentContentResolver`, `AttachmentCleanupWorker`.
* `InstantAIGate.Server.Endpoints.AttachmentEndpoints` — maps `POST /api/attachments` (`GatewayUser` policy).
* `InstantAIGate.Server.Configuration.HardwareProfilePolicy` & `StartupModelSettings` — hardware profile routing and multi-model autoload on boot.
* `InstantAIGate.Server.Hubs.GatewayHub` — central SignalR hub (`/hub/gateway`).
* `InstantAIGate.Server.Services.Workers.*` — `ModelStartupWorker`, `ModelDownloadWorker`, `MetricsBroadcasterWorker`.

**Invariants:**
* Health check `/health/live` returns `200 OK` without authorization.
* Health check `/health/ready` returns `503 Service Unavailable` until at least one model is loaded and status is `Ready`.
* SignalR hub is mapped to `/hub/gateway`; Claim-Check binary uploads are mapped to `POST /api/attachments`.
* `ApiKeyAuthMiddleware` authenticates all non-health and non-static-GET/HEAD requests in constant time.
* `GatewayExceptionMiddleware` catches `QueueFullException` (`429`), `TimeoutException` (`504`), model draining/inactive `InvalidOperationException` (`503`), and unhandled exceptions (`500`).

---

## RAM-Only Claim-Check Attachment Pipeline
**Files:**
* `src/InstantAIGate.Core/Dtos/Inference/AttachmentRefContent.cs`
* `src/InstantAIGate.Core/Dtos/Attachments/AttachmentUploadResponse.cs`
* `src/InstantAIGate.Server/Configuration/AttachmentStorageOptions.cs`
* `src/InstantAIGate.Server/Services/Attachments/IAttachmentStore.cs`
* `src/InstantAIGate.Server/Services/Attachments/InMemoryAttachmentStore.cs`
* `src/InstantAIGate.Server/Services/Attachments/AttachmentCleanupWorker.cs`
* `src/InstantAIGate.Server/Services/Attachments/IAttachmentContentResolver.cs`
* `src/InstantAIGate.Server/Services/Attachments/AttachmentContentResolver.cs`
* `src/InstantAIGate.Server/Endpoints/AttachmentEndpoints.cs`

**Role:** Moves heavy binary payloads off SignalR JSON frames while preserving strict zero-disk-write guarantees for Incognito / RAM-Only deployments.

**Invariants:**
* `AttachmentEndpoints` supports raw binary streams (`image/*`, `application/octet-stream`) and streaming `multipart/form-data` via `MultipartReader` — never `IFormFile` / `ReadFormAsync` (which buffer > 32 KB to disk).
* `InMemoryAttachmentStore` enforces `MaxAttachmentBytes` and aggregate `MaxTotalPoolBytes` via atomic `Interlocked` accounting, purges expired entries before rejecting capacity, and issues 128-bit cryptographic hex IDs.
* `AttachmentContentResolver` dereferences `AttachmentRefContent` at the `GatewayHub` boundary (`SendPromptDelta` and `DecodeSessionMessages`), throwing `GatewayOperationException(..., GatewayErrorCode.AttachmentNotFound, ...)` on missing/expired/already-consumed IDs.

---

## Central SignalR Hub
**File:** `src/InstantAIGate.Server/Hubs/GatewayHub.cs`
**Role:** Single entry point for the Data Plane (stateful chat inference, cancellation, pure prefill, stateless embeddings, model discovery) and Control Plane (multi-model lifecycle management, downloads, queue limits, dashboard telemetry).

### Hub Methods (Data Plane — `GatewayUser`)
| Method | Description |
| :--- | :--- |
| `JoinSession(sessionId, repoId)` | Creates or resumes a session bound to `repoId` (or primary chat model if empty) and binds to `Context.ConnectionId` |
| `LeaveSession(sessionId)` | Soft-releases session, returns context to the model's VRAM pool, notifies client |
| `DestroySession(sessionId)` | Hard-destroys session context slot in VRAM (`SuppressPool = true`), notifies client |
| `SendPromptDelta(sessionId, deltaMessage)` | Resolves `AttachmentRefContent`, rejects `ImageFileContent`, streams `SessionTokenDelta` via `ReceiveTokenDelta` |
| `CancelGeneration(sessionId)` | Gracefully cancels the active generation turn without destroying the session KV-cache |
| `RollbackSession(sessionId, targetPosition)` | Truncates session KV-cache to `targetPosition` |
| `ShiftSessionCache(sessionId, startPos, count)` | Applies sliding-window eviction to plain CPU KV-cache |
| `DecodeSessionMessages(sessionId, messages)` | Resolves `AttachmentRefContent` and prefills messages into KV-cache without generating tokens |
| `GetSessionTokenCount(sessionId)` | Returns current `PastTokens` count for the session |
| `GetGatewayStatus()` | Returns current `GatewayStatusDetails` snapshot (including `ActiveModelIds`) |
| `GetActiveModelDetailsAsync()` | Returns `NativeModelDetails` for the primary active model |
| `GetLoadedModelsDetailsAsync()` | Returns `IEnumerable<NativeModelDetails>` for all models currently loaded in VRAM |
| `SubscribeToModelDownload(repoId)` | Joins the `download_{repoId}` progress broadcast group |
| `UnsubscribeFromModelDownload(repoId)` | Leaves the `download_{repoId}` progress broadcast group |
| `GenerateEmbeddingsAsync(repoId, request)` | Generates vector embeddings using `IEmbeddingModelResolver` |
| `GetEmbeddingDimensionAsync(repoId)` | Returns embedding vector dimension (`n_embd`) using `IEmbeddingModelResolver` |

### Hub Methods (Control Plane — `GatewayAdmin`)
| Method | Description |
| :--- | :--- |
| `LoadModelAsync(repoId, profileName)` | Loads a model into the VRAM pool alongside existing models using `HardwareProfilePolicy` |
| `SwapModelAsync(repoId, profile)` | Type-scoped hot-swap: unloads only active models of the same `ModelType`, then loads the new model |
| `UnloadModelAsync(repoId)` | Drains and unloads a specific model from VRAM; resets state only if no models remain |
| `DownloadModelAsync(repoId)` | Enqueues a background model download job |
| `PurgeIdleContextsAsync(repoId)` | Frees pooled idle contexts for `repoId` (or across all models if `repoId` is empty) |
| `SetQueueLimitAsync(limit)` | Updates dynamic request queue capacity |
| `TriggerGarbageCollectionAsync()` | Triggers explicit managed GC |
| `ForceKillSessionAsync(sessionId)` | Immediately destroys a session and frees its native context slot |
| `GetModelsAsync()` | Lists `IEnumerable<ModelRegistryStatus>` for all loaded models |
| `GetQueueMetricsAsync()` | Returns `InferenceMetrics` (`ActiveLeases`, `PendingRequests`, `MaxQueueSize`) |
| `GetDashboardSnapshotAsync()` | Returns full `DashboardTelemetrySnapshot` |
| `SubscribeToDashboardTelemetry()` / `UnsubscribeFromDashboardTelemetry()` | Manages 1 Hz dashboard broadcast group membership |
| `GetActiveSessionsAsync()` | Returns `IReadOnlyList<SessionTelemetryDto>` |

---

## Hub Client Contract
**File:** `src/InstantAIGate.Server/Hubs/IGatewayHubClient.cs`
**Role:** Strongly-typed interface describing all server-to-client push callbacks.

| Method | Description |
| :--- | :--- |
| `ReceiveTokenDelta(SessionTokenDelta)` | Generated text chunk or completion marker (`IsDone = true`, `FinishReason`) |
| `ReceiveContextOverflow(ContextOverflowReport)` | Wire-safe context window overflow report |
| `ReceiveError(GatewayErrorEnvelope)` | Session-addressed operational error with deterministic `GatewayErrorCode` |
| `ReceiveSessionClosed(string)` | Confirmation that a session was closed |
| `ReceiveDownloadProgress(DownloadProgress)` | Real-time model download progress |
| `ReceiveQueuePosition(int)` | Inference queue position |
| `ReceiveLog(string, string, string)` | Server and native diagnostic logs (admin group only) |
| `ReceiveMetrics(InferenceMetrics, object)` | Active lease metrics and native model details (admin group only) |
| `ReceiveGatewayStatus(GatewayStatusDetails)` | Gateway operational status snapshot |
| `ReceiveDashboardTelemetry(DashboardTelemetrySnapshot)` | 1 Hz dashboard telemetry snapshot (telemetry group only) |

---

## Official .NET Client SDK & Imaging Extension
**Projects:**
* `src/InstantAIGate.Client/` — core SDK (`AddInstantAIGateClient`, `AddInstantAIGateDiagnostics`, `AddInstantAIGateModelTransfer`)
* `src/InstantAIGate.Client.Imaging/` — optional SkiaSharp image compression extension (`AddInstantAIGateImaging`)

**Key Components (`InstantAIGate.Client`):**
* `Transport/`: `GatewayConnection`, `GatewayConnectionPool` (`IGatewayConnectionPool`), `ScopedModelGatewayConnection`, `GatewayHubMethods`, `GatewayAdminHubMethods`, `GatewayErrorClassifier`.
* `Attachments/`: `GatewayAttachmentClient` (`IGatewayAttachmentClient`), `BinaryAttachment`, `GatewayAttachmentClientExtensions`.
* `Chat/`: `GatewayChatClient` (`IChatClient`, `IChatDiagnosticsClient`), `GatewayChatClientFactory`, `ChatMapReduceClient`, `ChatClientExtensions`, `ChatDiagnosticsClientExtensions`.
* `Context/`: `StatelessChatContextStrategy`, `MeasuredStatelessChatContextStrategy`, `ConversationalChatContextStrategy`, `CheckpointedChatContextStrategy`, `TokenLedgerChatContextStrategy`, `PrefixWarmedSessionGuard`, `GatewayChatContextSurgery`, `SessionReconnectGuard`.
* `Embeddings/`: `GatewayEmbeddingClient`, `GatewayEmbeddingClientExtensions` (`EmbedBatchParallelAsync`).
* `Telemetry/`: `GatewayTelemetryClient`, `GatewayStatusWatcher` (`IGatewayStatusWatcher`), `GatewayDiagnosticsClient`, `GatewayModelTransferClient`.

**Key Components (`InstantAIGate.Client.Imaging`):**
* `SkiaImageContextCompressor` (`IImageContextCompressor`), `ImageContextCompressionOptions` (Zero-Mutation default + presets `Original`, `High`, `Balanced`, `Compact`), `ImagingServiceCollectionExtensions`.

---

## Core Services, Native Engine, Workers & CLI
* **State & Sessions (`InstantAIGate.Core`):** `GatewayStateManager`, `SessionInferenceManager` (including `TurnCancellationScope` for lock-free `CancelGeneration`), `ModelManager`, `ModelProvider`, `EmbeddingModelResolver`, `DynamicRequestQueue`, `SystemHardwareTelemetryProvider`.
* **Native Boundary (`InstantAIGate.Native`):** `LlamaInference` (`IInferenceEngine` + `IDetailedInferenceEngine`), `BackendFacade`, `VisionFacade`, `BpeStreamDecoder`, `RepetitionGuard`, `LlamaModelLocator`, `NativeModelValidator`, `NativeStreamRedirector`.
* **Provisioning (`InstantAIGate.SSR`):** `ModelCatalogService`, `ParallelModelDownloader`.
* **Dashboard (`InstantAIGate.Dashboard`):** Blazor WebAssembly Control Plane UI (`MemoryLeakAnalyzer`, `DashboardTelemetryClient`, `UiCommandService`).
* **CLI (`InstantAIGate.Cli`):** Reference interactive console client (`LocalGatewayClient`, `RemoteGatewayClient`, `GatewayClientProxy`).

---

## Usage Notes for AI Agents
* **Multi-Model Invariant:** Never assume only one model is loaded in `ModelManager` or `ModelProvider`. Always resolve settings and contexts by `repoId`.
* **RAM-Only Attachment Invariant:** Never use `IFormFile` / `ReadFormAsync` or write staged attachments to temporary files on `POST /api/attachments`.
* **Package Isolation:** Keep `InstantAIGate.Client` free of SkiaSharp and UI dependencies; native imaging belongs strictly in `InstantAIGate.Client.Imaging`.
* **SignalR Contract Updates:** Keep `IGatewayHub.cs`, `IGatewayHubClient.cs`, `GatewayHub.cs`, `GatewayHubMethods.cs`, and CLI clients synchronized.
* **Reserved Prototype:** `PrefixTreeContextPool.cs` is a standalone prototype for prefix caching and is not registered in DI.