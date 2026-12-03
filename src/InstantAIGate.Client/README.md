# InstantAIGate.Client

Official .NET SignalR client SDK for InstantAIGate. Provides a typed, capability-segregated transport layer, reusable KV-cache context strategies, and verified context mechanics over `/hub/gateway`.

The governing goal: **no consumer should have to call the SignalR hub directly.** Anything that requires hand-written hub invocations, duplicated KV-cache verification, or a second `HubConnection` is treated as an SDK gap.

## Architectural Boundaries

`InstantAIGate.Client` is a thin, composable SDK. It owns transport and mechanics; consumers own domain policy.

### In Scope

- **Transport Plane** (`IGatewayConnection`): `HubConnection` lifecycle, Bearer authentication, reconnect backoff, and readiness gating. Readiness is fed by the server's `ReceiveGatewayStatus` push, so a steady-state turn costs no readiness round-trip.
- **Capability Clients** (interface segregation):
  - `IChatClient` — multimodal `ChatMessage` completion and token streaming.
  - `IChatMapReduceClient` — checkpointed Map-Reduce over a pinned warm prefix.
  - `IGatewayEmbeddingClient` — dense vectors, plus bounded-parallel batching via extensions.
  - `IGatewayTelemetryClient` — read-only Data Plane inspection.
  - `IChatDiagnosticsClient` — per-turn `FinishReason` and post-turn cached token count.
  - `IGatewayDiagnosticsClient` — read-only Admin Plane hardware/session/queue telemetry (opt-in).
  - `IModelTransferClient` — model download progress as a push stream (opt-in).
- **Context Strategy Plane** (`IChatContextStrategy`): `Stateless`, `Conversational`, `Checkpointed`, and `TokenLedger` strategies mapped onto the gateway's lifecycle primitives.
- **Context Surgery Mechanics** (`IChatContextSurgery`): `Trim`, `Compact`, `Nuke` — the physical KV-cache mutation, hardware-aware mechanism selection, and post-mutation verification. Prompt wording, chunking, and dialogue policy stay with the consumer and are supplied as factories.

### Strictly Out of Scope

- **Domain / product orchestration**: RAG pipelines, citation parsing, diff optimization, chat-history storage, prompt authoring. Surgery executes mechanics; it never decides what the conversation should say.
- **Third-party engine adapters**: no references to vector databases or UI frameworks. Consumers write thin adapters in their own projects.
- **Control Plane mutations**: `LoadModel` / `SwapModel` / `UnloadModel` / `PurgeIdleContexts` / `SetQueueLimit` / `TriggerGarbageCollection` / `ForceKillSession` remain administrative operations outside this SDK. Only read-only admin observation is wrapped.

## Correctness Guarantees

- **Reconnect strictness.** A retained session is re-joined when the transport connection identity changes, and the retained token count is verified against the last sealed baseline. A shortfall throws `GatewaySessionLostException` instead of silently continuing on an evicted cache.
- **Authoritative stream termination.** The end of a turn is a terminal push (`IsDone`, `ReceiveError`, `ReceiveContextOverflow`, `ReceiveSessionClosed`) or a connection lifecycle event — never the return of the prompt RPC. `GatewayOptions.StreamCompletionGracePeriod` only bounds a server that returns without ever emitting a marker.
- **Verified mutations.** Every surgery operation reads the cached token count back from the gateway and fails loudly on divergence between the client ledger and the server KV-cache.
- **Turn isolation per connection.** Streaming turns hold a connection-scoped gate, so an operational error raised for one session cannot complete another session's channel. Consequence: streaming turns on the same connection are serialized; independent connections stay fully parallel.

## Known Limitations

These are wire-contract gaps, not SDK defects. They are recorded in `docs/adr/ADR-0001-gateway-wire-contract-gaps.md` and require a coordinated Server + Core + Client release.

| Gap | Effect on consumers |
| --- | --- |
| **G1** — generation cancellation never reaches the server | A local "Stop" cancels enumeration only; the server keeps decoding. |
| **G2** — operational errors carry no addressee and no code | Errors are bare strings, hence the per-connection turn gate and substring-based retry classification. |
| **G3** — faithful KV-cache re-decode is not expressible | `Trim` is unavailable under FlashAttention / GPU offload and throws `NotSupportedException` directing the caller to `CompactAsync`. The SDK never substitutes regenerated content for a promised content-preserving operation. |

## Quick Start (Data Plane)


```services.AddInstantAIGateClient(options =>
{
    options.BaseUrl = "http://localhost:5000";
    options.ApiKey = Environment.GetEnvironmentVariable("Gateway__ApiKey")!;
    options.ClientId = "my-app";
});

await using var chat = chatClientFactory.Create(ChatContextPolicy.Conversational);
await foreach (string token in chat.StreamAsync("Explain KV-cache rollback.", ct))
{
    Console.Write(token);
}
```

## Turn Diagnostics

`IChatClient` stays minimal; diagnostics are an opt-in capability check, not a breaking interface change.


```IChatDiagnosticsClient diagnostics = chat.AsDiagnostics();
ChatTurnResult turn = await diagnostics.CompleteDetailedAsync(new ChatMessage("user", "Summarize."), ct);
// turn.FinishReason distinguishes a normal stop from an interrupted generation.
// turn.PastTokens costs one additional GetSessionTokenCount read after the turn seals.
```

## Context Surgery

Surgery requires a ledger strategy the consumer owns, because the Data Plane exposes neither turn boundaries nor turn text.


```var ledger = new TokenLedgerChatContextStrategy();
await using var chat = chatClientFactory.Create(ledger);
// ... first turn establishes the system prefix, later turns append the conversation ...

var surgery = new GatewayChatContextSurgery(chat, ledger, connection, telemetry);
ContextSurgeryResult trimmed = await surgery.TrimAsync(keepRecentTurns: 4, ct);   // CPU / plain KV profiles
ContextSurgeryResult cleared = await surgery.NukeAsync(ct);
```

`Compact` additionally takes the existing Map-Reduce pipeline and caller-supplied prompt factories:


```var surgery = new GatewayChatContextSurgery(chat, ledger, connection, telemetry, mapReduce,
    new ChatContextSurgeryOptions
    {
        PrefixMessage = new ChatMessage("system", "You are a precise assistant."),
        DistillPromptFactory = text => new ChatMessage("user", $"Condense:\n{text}"),
        FinalPromptFactory = notes => new ChatMessage("user", $"Merge into one summary:\n{notes}")
    });

ContextSurgeryResult compacted = await surgery.CompactAsync(ct);
```

## Bounded-Parallel Embeddings

The sequential contract is unchanged; throughput is an extension with consumer-configured concurrency and retry.


```IReadOnlyList<EmbeddingResponse> vectors = await embeddingClient.EmbedBatchParallelAsync(
    chunks,
    new EmbeddingBatchOptions(MaxConcurrency: 4) { MaxRetryAttempts = 3 },
    progress,
    ct);
```

Results keep input order. Queue-capacity rejections are retried with exponential backoff instead of failing the batch.

## Opt-in Admin Telemetry

Admin observation needs an Admin-role key and owns a separate connection, so Data Plane consumers are never forced to hold that credential.


```services.AddInstantAIGateDiagnostics(options =>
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

The watch stream consumes the server broadcast at its native cadence, restores its subscription after a reconnect, and always unsubscribes when the enumerator ends.

## Opt-in Download Progress


```services.AddInstantAIGateModelTransfer();   // reuses the Data Plane connection

await foreach (GatewayStatusDetails status in transferClient.WatchDownloadAsync("qwen3-4b-instruct", ct))
{
    Console.WriteLine($"{status.ProgressPercentage:F1}% ({status.BytesPerSecond / 1048576:F1} MB/s)");
}
```

## Evolution & Contribution Rules

- **Extend via strategies and extensions, not parameters.** New KV-cache behaviors implement `IChatContextStrategy`; new capabilities arrive as interfaces, DTOs, extensions, and opt-in DI. Published interfaces never gain members or parameters.
- **Zero consumer leakage.** Never hardcode consumer names in session IDs or messages; use `GatewayOptions.ClientId`.
- **No magic strings.** Hub method names resolve through `nameof` on `IGatewayHub` (`GatewayHubMethods`) or `IGatewayHubAdmin` (`GatewayAdminHubMethods`). Server-to-client callback names are literals in those same tables, because the callback contract lives in the server host rather than in the Core package.
- **No hardcoded limits.** Paths, keys, concurrency, grace periods, and retry policy come from options with `Validate()`.
- **Synchronized releases.** `InstantAIGate.Client` is versioned and packed alongside `InstantAIGate.Core` to guarantee wire-protocol compatibility.
- **XML documentation.** All public types and members carry `///` docs explaining why the contract exists. The release build treats warnings as errors.

## License

Licensed under the Apache License 2.0. See `LICENSE` for details.
