# ADR-0001: Gateway wire-contract gaps deferred to wave 2

- Status: Accepted (deferral). Wave 1 implemented and shipped in `InstantAIGate.Client` 1.8.0.
- Scope: `InstantAIGate.Core` contracts, `InstantAIGate.Server` hub, `InstantAIGate.Client` SDK
- Decision owner: Technical Product Owner

## Context

The SDK release line `1.8.0` is built strictly on top of the **existing** Core/Server surface.
The governing filter for the gateway product status (Foundation) permits only targeted defect
fixes and additive integration; changing the wire contract requires a coordinated
Server + Core + Client release and an explicit decision.

Three gaps were identified while implementing the SDK capabilities. All three are real
limitations of the published contract, not SDK defects, and none of them can be closed
inside the client library without fabricating behavior.

## Gaps

### G1 — Generation cancellation never reaches the server

- Evidence: `IGatewayHub.SendPromptDelta(string sessionId, ChatMessage deltaMessage)` is declared
  without a `CancellationToken`, and the Data Plane exposes no stop method.
  `ForceKillSessionAsync` is Admin-only and destroys the slot and its KV-cache.
- Impact: a consumer "Stop" action cancels the local enumeration but the server keeps decoding,
  burning CPU/GPU and occupying the session execution gate.
- Required change: a new Data Plane method plus honoring cancellation inside the inference loop,
  with an assessment of the effect on `SessionInferenceManager.AcquireSessionExecutionGateAsync`.

### G2 — Operational errors carry no addressee and no code

- Evidence: `ReceiveError(string message)` is a bare string. `JoinSession`, `RollbackSession` and
  `ShiftSessionCache` report domain failures through this callback instead of faulting the RPC.
- Impact: the SDK cannot route an error to its owning session, so streaming turns on one
  connection must be serialized (connection-scoped turn gate), and recoverable-error
  classification still relies on message substrings.
- Required change: a structured envelope (`SessionId`, error code, message) in Core + Server + SDK.

### G3 — Faithful KV-cache re-decode is not expressible on the Data Plane

- Evidence:
  - `ShiftMemoryRangeAsync` throws `NotSupportedException` under FlashAttention or GPU offload
    (`llama_memory_can_shift == false`), and the documented fallback is "rollback and re-decode".
  - `IGatewayHub.SendPromptDelta` accepts no `InferenceSettings`, so a client cannot request
    decode-only replay (`MaxTokens = 0`) or a fixed seed.
  - `ISessionInferenceManager.AppendSessionTokens` and `GetSessionPrefixTokens` exist in Core but
    are **not** part of `IGatewayHub`, so there is no wire path to restore a known token sequence.
- Impact: after a rollback the retained turns can only be replayed as fresh generation, which
  produces new assistant output. A content-identical `Trim` on FlashAttention / GPU profiles is
  therefore impossible from the SDK.
- Required change: either a decode-only replay method accepting a transcript, or a token-restore
  primitive exposed on the Data Plane.

## Decision

1. Wave 1 (`1.8.0`) implements only what the existing primitives support:
   - `Nuke` — `DestroySession` plus verification that the cached token count is zero.
   - `Trim` on CPU / plain KV-cache profiles — `ShiftSessionCache` plus verification and ledger
     rebaselining, so a subsequent trim can still address the surviving turns.
   - `Compact` — distillation through the existing checkpointed Map-Reduce pipeline followed by
     session recreation and prefix re-warm-up.
2. `Trim` on FlashAttention / GPU-offload profiles fails loudly with `NotSupportedException`
   directing the caller to `CompactAsync`. The SDK never silently substitutes regenerated content
   for a promised content-preserving operation.
3. `ContextSurgeryMechanism.RollbackRedecode` remains declared and reserved for wave 2.
4. G1, G2 and G3 are implemented in wave 2, after the SDK is fully assembled over the existing
   core functionality, as a coordinated Server + Core + Client release.

## Wave 1 outcome

Shipped in `InstantAIGate.Client` 1.8.0:

- Reconnect strictness and post-reconnect token verification for retained sessions, shared by the
  conversational and checkpointed strategies through one guard component.
- A connection-scoped streaming turn gate that isolates unaddressed `ReceiveError` pushes (G2
  stopgap), with the serialization consequence documented on the transport.
- Terminal-marker-authoritative stream completion, removing silent token loss when the prompt RPC
  returns before its pushed callbacks are processed.
- A single internal error classifier for both session-loss retries and queue-capacity retries.
- A client-maintained per-turn token ledger capturing both sides of every turn, because the Data
  Plane exposes neither turn boundaries nor turn text.
- Verified context surgery (`Trim` on CPU profiles, `Compact`, `Nuke`), per-turn diagnostics,
  bounded-parallel embeddings, read-only Admin Plane telemetry, and push-based download progress.

Every guarantee above is covered by deterministic tests: seam-based unit tests for lifecycle and
ledger behavior, and in-memory SignalR fixtures for streaming, surgery, and push subscriptions.
Streaming incrementality is proven by a producer/consumer rendezvous rather than wall-clock
timing, so the assertion cannot flake on a loaded machine.

## Consequences

- Consumers on the default server profile (`FlashAttention: true`, `GpuLayerCount: 99`) get
  `Compact` and `Nuke`, but not `Trim`. This is documented in the capability XML docs and the
  package README.
- The connection-scoped turn gate and the substring-based error classifier remain in place as
  documented stopgaps until G2 lands.
- Client-side "Stop" remains a local-only cancellation until G1 lands.
- Wave 2 must version Server, Core and Client together; the SDK cannot adopt a structured error
  envelope or a replay primitive unilaterally without breaking older servers.
