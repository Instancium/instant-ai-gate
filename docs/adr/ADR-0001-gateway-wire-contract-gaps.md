# ADR-0001: Gateway wire-contract gaps (Wave 1 and Wave 2)

- Status: Implemented. Wave 1 shipped in `1.8.0`; Wave 2 (G1, G2, G3) implemented and shipped in `1.9.0`.
- Scope: `InstantAIGate.Core` contracts, `InstantAIGate.Native` inference, `InstantAIGate.Server` hub, `InstantAIGate.Client` SDK, `InstantAIGate.Cli`
- Decision owner: Technical Product Owner

## Context

The SDK release line `1.8.0` (Wave 1) was built strictly on top of the existing Core/Server surface.
Three real limitations of the published wire contract were identified and deferred to a coordinated
Server + Core + Client + CLI release (Wave 2, `1.9.0`).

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

## Wave 1 outcome (`1.8.0`)

- Reconnect strictness and post-reconnect token verification via `SessionReconnectGuard`.
- Terminal-marker-authoritative stream completion (`StreamCompletionGracePeriod`).
- Centralized `GatewayErrorClassifier`, client-maintained `TokenLedgerChatContextStrategy`,
  CPU-profile `Trim`, `Compact`, `Nuke`, per-turn diagnostics, bounded-parallel embeddings,
  read-only Admin Plane telemetry, and push-based download progress.

## Wave 2 outcome (`1.9.0`)

- All three deferred wire-contract gaps (G1, G2, G3) are closed across Core, Native, Server, Client,
  and CLI with full unit, transport-fixture, and real-model integration test coverage.
- Both Wave 1 stopgaps (`ConnectionTurnGate` serialization and substring-based session error matching)
  have been removed.
- Consumers on default GPU / FlashAttention profiles now have full verified `Trim` (`RollbackRedecode`),
  `Compact`, and `Nuke` support, concurrent multi-session multiplexing on one connection, and graceful
  server-side generation cancellation.
