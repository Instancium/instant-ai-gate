# ADR-0001: Gateway wire-contract gaps (Wave 1 and Wave 2)

- Status: Implemented. Wave 1 shipped in `1.8.0`; Wave 2 (G1, G2, G3) and Claim-Check binary transport implemented in `1.9.0`.
- Scope: `InstantAIGate.Core` contracts, `InstantAIGate.Native` inference, `InstantAIGate.Server` hub & attachment endpoints, `InstantAIGate.Client` SDK, `InstantAIGate.Client.Imaging`, `InstantAIGate.Cli`
- Decision owner: Technical Product Owner

## Context

The SDK release line `1.8.0` (Wave 1) was built strictly on top of the existing Core/Server surface.
Three real limitations of the published wire contract were identified and deferred to a coordinated
Server + Core + Client + CLI release (Wave 2, `1.9.0`). During desktop client integration, a fourth
transport bottleneck was also addressed in `1.9.0`: binary multimodal attachments traversing SignalR
JSON frames as Base64.

## Gaps

### G1 — Generation cancellation never reaches the server

- Problem: `IGatewayHub.SendPromptDelta` had no Data Plane stop primitive, and `ForceKillSessionAsync`
  was Admin-only and destroyed the slot and its KV-cache.
- Resolution in `1.9.0`:
  - SignalR transport (`GatewayTransportOptions` + `Program.cs` + `appsettings.json`) exposes
    `MaximumParallelInvocationsPerClient` (default `8`, clamped to `[2, 64]`), guaranteeing that
    `CancelGeneration` never queues behind an active `SendPromptDelta`.
  - `Core` adds `TurnCancellationScope` and `BeginTurnCancellation` / `CancelActiveGeneration` on
    `ISessionInferenceManager` / `SessionInferenceManager`. Cancellation does not acquire
    `ExecutionGate` (preventing deadlocks) and preserves the session and its KV-cache.
  - `LlamaInference` links prefill and generation loops to `TurnCancellationScope.Token`, accounts
    `PastTokens` and `TokenSequence` strictly for decoded batches/tokens (synchronized in `finally`),
    flushes `BpeStreamDecoder`, and emits `SessionTokenDelta(..., IsDone: true, FinishReason: "cancelled")`.
  - `IGatewayHub` / `GatewayHub` expose Data Plane RPC `CancelGeneration(string sessionId)`.
    `GatewayChatClient` and `RemoteGatewayClient` send best-effort `CancelGeneration` notifications
    when the local `CancellationToken` triggers.

### G2 — Operational errors carry no addressee and no code

- Problem: `ReceiveError(string message)` was a bare string with no session identity and no error code,
  forcing a connection-wide turn gate (`ConnectionTurnGate`) and substring-based retry heuristics.
- Resolution in `1.9.0`:
  - `Core` adds `GatewayErrorCode`, wire-safe `GatewayErrorEnvelope(string? SessionId, GatewayErrorCode Code, string Message)`,
    and `GatewayOperationException : InvalidOperationException` with `FromEnvelope`.
  - `IGatewayHubClient.ReceiveError` and all `GatewayHub` error pushes (`JoinSession`, `SendPromptDelta`,
    `RollbackSession`, `ShiftSessionCache`, `DecodeSessionMessages`) emit `GatewayErrorEnvelope` with
    deterministic exception-to-code mapping. `LlamaInference` throws `KeyNotFoundException` on missing
    sessions to match `SessionInferenceManager`.
  - `GatewayChatClient` filters `GatewayErrorEnvelope` by `SessionId` and faults the turn with
    `GatewayOperationException.FromEnvelope`. `ConnectionTurnGate` and `ConnectionTurnGateRegistry` are
    removed, unlocking true concurrent multi-session streaming over a single `IGatewayConnection`.
  - `GatewayErrorClassifier` replaces substring checks with `GatewayOperationException` (`SessionNotFound`
    and `QueueFull`), keeping `QueueFullException` and `HubException` capacity checks for embedding RPCs.
    `RemoteGatewayClient` routes `GatewayErrorEnvelope` per session and retries on `SessionNotFound`.

### G3 — Faithful KV-cache re-decode is not expressible on the Data Plane

- Problem: `ShiftMemoryRangeAsync` throws `NotSupportedException` under FlashAttention or GPU offload
  (`llama_memory_can_shift == false`), and the Data Plane lacked a decode-only prefill primitive.
- Resolution in `1.9.0`:
  - `IInferenceEngine` / `LlamaInference` add `DecodeMessagesAsync(sessionId, messages, ct)`: formats
    chat template with `add_ass = false`, strips duplicate BOS when `pastTokens > 0`, validates context
    capacity without generation reserve (`ContextOverflowException`), runs pure prefill (`logits = 0`)
    without sampling or token generation, and synchronizes `PastTokens` / `TokenSequence`.
  - `IGatewayHub` / `GatewayHub` expose `DecodeSessionMessages(sessionId, messages)` (rejecting
    `ImageFileContent` on the remote plane and reporting overflow/errors via `GatewayErrorEnvelope`).
    The server performs no implicit rollback or history mutation.
  - `GatewayChatContextSurgery.TrimAsync` executes a strictly client-orchestrated `RollbackRedecode`
    pipeline under `FlashAttention || GpuLayers > 0`: validates retained transcript completeness before
    any server call, invokes `RollbackAsync(prefixEnd)` and verifies `GetTokenCountAsync == prefixEnd`,
    sequentially calls `DecodeMessagesAsync([userMessage, assistantMessage])` while verifying strict
    token growth (`turnEnd > cursor`), synchronizes the ledger via `InvalidateTurns(cursor)` on mid-way
    failure, and rebaselines retained spans before returning `ContextSurgeryMechanism.RollbackRedecode`.

### G4 — Binary Multimodal Payloads Over SignalR JSON Frames (Claim-Check)

- Problem: Sending multimodal images as `ImageBase64Content` inside SignalR JSON frames breaks under
  the default 32 KB limit and, even when raised, incurs +33% Base64 overhead, LOH pressure, and
  WebSocket Head-of-Line blocking.
- Resolution in `1.9.0`:
  - `Core` adds `AttachmentRefContent(string AttachmentId, string MediaType)` (`type = "attachment_ref"`)
    alongside `ImageBase64Content` (100% backward compatible), `AttachmentUploadResponse`, and
    `GatewayErrorCode.AttachmentNotFound = 10`.
  - `Server` implements a strictly **RAM-only** `InMemoryAttachmentStore` (bounded per-item and
    aggregate pool bytes, short TTL, single-use consume-on-read, `AttachmentCleanupWorker`, zero disk
    writes for Incognito / RAM-Only compatibility) and exposes `POST /api/attachments` supporting both
    raw binary streams and streaming `multipart/form-data` (via `MultipartReader`, bypassing ASP.NET Core
    disk buffering) protected by `ApiKeyAuthMiddleware` (`GatewayUser`).
  - `GatewayHub` transparently dereferences `AttachmentRefContent` via `IAttachmentContentResolver` in
    `SendPromptDelta` and `DecodeSessionMessages`, emitting `GatewayErrorEnvelope(..., AttachmentNotFound, ...)`
    when an attachment is missing, already consumed, or expired.
  - `Client` adds `IGatewayAttachmentClient` (`GatewayAttachmentClient`, `PrepareMessageAsync`) with
    optional `InlineAttachmentThresholdBytes` fallback, plus graduated SDK helpers
    (`GatewayConnectionPool`, `ScopedModelGatewayConnection`, `GatewayStatusWatcher`,
    `MeasuredStatelessChatContextStrategy`, `PrefixWarmedSessionGuard`) and the companion
    `InstantAIGate.Client.Imaging` package (`SkiaImageContextCompressor`).

## Wave 1 outcome (`1.8.0`)

- Reconnect strictness and post-reconnect token verification via `SessionReconnectGuard`.
- Terminal-marker-authoritative stream completion (`StreamCompletionGracePeriod`).
- Centralized `GatewayErrorClassifier`, client-maintained `TokenLedgerChatContextStrategy`,
  CPU-profile `Trim`, `Compact`, `Nuke`, per-turn diagnostics, bounded-parallel embeddings,
  read-only Admin Plane telemetry, and push-based download progress.

## Wave 2 outcome (`1.9.0`)

- All deferred wire-contract gaps (G1, G2, G3) and binary Claim-Check staging (G4) are closed across
  Core, Native, Server, Client, Client.Imaging, and CLI with full unit, transport-fixture, and
  integration test coverage.
- Both Wave 1 stopgaps (`ConnectionTurnGate` serialization and substring-based session error matching)
  have been removed.
- Consumers on default GPU / FlashAttention profiles now have full verified `Trim` (`RollbackRedecode`),
  `Compact`, and `Nuke` support, concurrent multi-session multiplexing on one connection, graceful
  server-side generation cancellation, RAM-only Claim-Check binary uploads, and optional SkiaSharp
  context-budget image preparation.