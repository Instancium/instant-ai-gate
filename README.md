<p align="center">
  <img src="media/ig-logo.png" alt="InstantAIGate logo" height="180" />
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-10-512BD4?style=flat-square&logo=.net&logoColor=white" alt=".NET 10">
  <img src="https://img.shields.io/badge/SignalR-Real--Time-blueviolet?style=flat-square&logo=.net&logoColor=white" alt="SignalR Real-Time">
  <img src="https://img.shields.io/badge/Hardware-CPU%20%26%20GPU%20%26%20Vulkan-flash?style=flat-square" alt="Hardware Support">
  <img src="https://img.shields.io/badge/Engine-llama.cpp-orange?style=flat-square" alt="llama.cpp">
  <img src="https://img.shields.io/badge/license-Apache%202.0-green?style=flat-square" alt="License">
</p>

**InstantAIGate** is a high-throughput, deterministic AI inference gateway developed by Instancium, an independent R&D laboratory. Engineered on a compiled, cross-platform .NET 10 architecture with direct native memory bindings, it establishes Architectural Autonomy and Vendor Independence by allowing teams to deploy production-grade AI solutions within a controlled data perimeter.

## The Philosophy: Controlled AI Context & Specialized Stability

Unlike conventional stateless proxies that attempt one-size-fits-all universality, InstantAIGate is purpose-built for deep, production-grade memory control and deterministic behavior.

- **Architectural Specialization:** The Qwen family of models (`Qwen3`, `Qwen3-VL`, `Qwen3-Embedding`) is our reference architecture and first-class citizen. While the underlying boundary (`llama.cpp` / `mtmd`) is model-agnostic, additional model families are integrated only after strict validation, determinism checks, and hardware-profile tuning via the `config/model_catalog.json` curation pipeline.
- **True State Transparency:** We reject opaque server-side mitigations like hidden sliding windows, lossy token summarization, or unseen system prefixes. Clients gain direct visibility into exact token boundaries, physical cache reservations, and state shifts.

> You cannot control an intelligence if you do not control its memory. InstantAIGate provides the raw primitives to manage conversational state explicitly, reliably, and deterministically.

For a definitive list of officially supported and tested model configurations, refer to [`config/model_catalog.json`](config/model_catalog.json).

## Key Features

### 1. Multi-Model VRAM Pool & Orchestration
- **Concurrent Residency:** Host generative chat/vision models (`LLM` / `VLM`) and dedicated `Embedding` models side-by-side in GPU VRAM without contention.
- **Isolated Context Pools:** Each loaded model maintains its own independent context pool (`MaxContexts`), active lease counter, and concurrency semaphore.
- **Targeted Operations:** Execute type-scoped hot-swaps (`SwapModelAsync`), bounded graceful unloads (15 s drain guard), or targeted VRAM purges (`PurgeIdleContextsAsync`) without disrupting parallel workloads.

### 2. Native Embeddings & Auto-Routing
- **High-Throughput Vector Generation (`GenerateEmbeddingsAsync`):** Stateless batch token decoding with optional L2 unit-vector normalization.
- **Dimension Introspection (`GetEmbeddingDimensionAsync`):** Query native vector width (`n_embd`) directly to provision vector indices prior to ingestion.
- **Intelligent Auto-Routing:** Embedding requests missing a repository ID (or targeting a non-embedding chat model) are automatically routed to the active dedicated embedding model via `EmbeddingModelResolver`. `HardwareProfilePolicy` also ensures embedding models are never booted under chat profiles when an `Embedding` profile is defined.

### 3. Direct KV-Cache Control & Verified Context Surgery
- **Prefix Checkpointing (`RollbackSession`):** Deterministically truncate the KV-cache suffix to a fixed token boundary without re-evaluating preceding prefixes (backed by `llama_memory_seq_rm`). Fully supported across both CPU and GPU/FlashAttention execution modes.
- **Pure Prefill (`DecodeSessionMessages`):** Decodes retained turns directly into the KV-cache without sampling or regenerating assistant text, powering verified client-orchestrated `RollbackRedecode` trimming on GPU / FlashAttention profiles.
- **Selective Sequence Shifting (`ShiftSessionCache`):** Native sliding-window eviction (`llama_memory_seq_rm` + `llama_memory_seq_add`) for plain CPU KV-cache configurations with a pre-flight `llama_memory_can_shift` guard.
- **Context Recycling:** Pre-allocated native `llama_context` slots are pooled and reused across sessions to minimize allocation latency.

### 4. Zero-Mutation Policy, Graceful Cancellation & Fail-Safe Guards
- **Zero-Mutation Policy:** What you send is exactly what resides in memory — no silent pruning or hidden prompt rewrites.
- **Graceful Server-Side Cancellation (`CancelGeneration`):** Halts native decoding immediately while keeping the session slot and its KV-cache intact, emitting a clean terminal delta (`FinishReason = "cancelled"`).
- **Pre-Flight Context Guard:** Token capacity is validated *before* dispatching to native decoding; breaches emit a wire-safe `ContextOverflowReport` (mapped to `ContextOverflowException` in .NET clients).
- **Session-Addressed Error Envelopes:** Operational failures arrive as structured `GatewayErrorEnvelope` records carrying `SessionId` and deterministic `GatewayErrorCode` values, enabling true concurrent multi-session multiplexing over a single SignalR connection.
- **UTF-8 BPE Stream Safety & Loop Guard:** `BpeStreamDecoder` preserves split multibyte UTF-8 sequences across BPE token boundaries, while `RepetitionGuard` detects and aborts degenerate n-gram repetition loops.

### 5. Dual-Channel Transport: SignalR Control/Stream Bus + RAM-Only Claim-Check HTTP
- **Full-Duplex SignalR Bus (`/hub/gateway`):** Handles KV-cache sessions, real-time token streaming (`ReceiveTokenDelta`), cancellation (`CancelGeneration`), context surgery, and push telemetry.
- **Strictly RAM-Only Claim-Check Uploads (`POST /api/attachments`):** Accepts raw binary streams or streaming `multipart/form-data` (bypassing ASP.NET Core temporary disk buffering for full Incognito / RAM-Only compatibility) into a memory-bounded, short-TTL `InMemoryAttachmentStore`. SignalR frames carry only lightweight `AttachmentRefContent` IDs, eliminating +33% Base64 overhead, LOH pressure, and WebSocket Head-of-Line blocking.
- **Backward-Compatible Inline Fallback (`InstantAIGate:Gateway:MaximumReceiveMessageBytes`):** Configurable between 32 KB and 16 MiB for small inline `image_base64` payloads; `ImageFileContent` remains rejected on the remote plane for defense-in-depth.
- **Constant-Time RBAC:** `ApiKeyAuthMiddleware` validates Bearer tokens (`Authorization: Bearer` or `?access_token=`) in constant time across both `/hub/gateway` and `/api/attachments`.

### 6. Real-Time Observability
- **Event-Driven Telemetry:** Admin metrics (VRAM leases, queue backpressure), native model details, and gateway operational state transitions are streamed reactively via `MetricsBroadcasterWorker`.
- **Vendor-Agnostic Hardware Telemetry:** `SystemHardwareTelemetryProvider` aggregates process/host RAM, CPU load, and GPU VRAM via `CompositeVramProbe` (Windows DXGI + PDH, Linux DRM sysfs, and Vulkan `DEVICE_LOCAL` heap introspection).
- **Native Log Interception:** OS-level C++ `stderr` from `llama.cpp` and `mtmd` is captured by `NativeStreamRedirector` and piped to admin clients via `SignalRLoggerProvider`.

### 7. Autonomous Startup Pipeline (SSR)
- **Self-Service Provisioning (`InstantAIGate.SSR`):** Configure startup model lists (`InstantAIGate:StartupModel:Models`) with distinct hardware profiles. `ModelStartupWorker` resolves catalog entries, downloads missing GGUF and `mmproj` assets in parallel, validates GGUF headers natively (`VocabOnly`), and loads models sequentially.
- Orchestrator-ready HTTP probes: `/health/live` and `/health/ready`.

### 8. VRAM Leak Protection & Resilience
- **Disconnect Grace Period:** Network drops preserve session KV-cache in VRAM for `InstantAIGate:Sessions:DisconnectGracePeriodSeconds` (default: 30 s), allowing seamless session resumption via `JoinSession`.
- **Safe Eviction:** Idle sessions exceeding `IdleTimeoutMinutes` (default: 3 min) synchronize with per-session `ExecutionGate` semaphores before releasing native contexts, preventing `llama_decode` use-after-free crashes.

### 9. Diagnostic Web Dashboard *(Experimental)*
> **Experimental Feature:** `InstantAIGate.Dashboard` is currently in an experimental stage. UI workflows, metrics heuristics, and control-plane endpoints may change in minor releases.

A Blazor WebAssembly diagnostic console (`src/InstantAIGate.Dashboard`) served directly by `InstantAIGate.Server` and connected to the Control Plane (`/hub/gateway`, requires Admin API key):
- **1 Hz Hardware & Memory Retention Diagnostics:** Visualizes GPU VRAM (or Unified Memory on CPU-only hosts), compares loaded weights and estimated KV-cache against process memory, and flags suspected native memory retention or VRAM spillover risk.
- **Model Pool & Session Control:** Inspects per-model context slots (active leases, idle pooled contexts, unallocated slots) and active sessions with context fill bars, with guarded two-step controls to purge idle contexts, unload models, force-kill sessions, trigger .NET GC, or adjust queue limits.
- **Throughput & Native Log Terminal:** Tracks aggregate Prompt/Eval TPS and queue utilization alongside a live filterable native log stream and an in-memory admin operation audit journal.

## Architecture

InstantAIGate enforces strict separation across client SDKs, optional native imaging, the ASP.NET Core gateway host, self-service model provisioning, and the native P/Invoke boundary.

<p align="center">
  <img src="media/architecture.svg" alt="InstantAIGate Architecture Diagram" width="800"/>
</p>

| Module | Responsibility |
| --- | --- |
| `InstantAIGate.Core` | Domain DTOs (`ChatMessage`, `AttachmentRefContent`, `AttachmentUploadResponse`, `GatewayErrorEnvelope`), exceptions, `IGatewayHub` / `IGatewayHubAdmin` contracts, `ModelManager`, `ModelProvider`, `SessionInferenceManager`, `DynamicRequestQueue`, `EmbeddingModelResolver`, `GatewayStateManager`, `SystemHardwareTelemetryProvider`. |
| `InstantAIGate.Native` | P/Invoke bindings (`LlamaNative`, `GgmlNative`, `MtmdNative`), `LlamaInference`, `BpeStreamDecoder`, `RepetitionGuard`, `NativeModelValidator`, Windows DXGI/PDH & Vulkan VRAM probes, and platform native runtimes. |
| `InstantAIGate.SSR` | Self-Service Runtime (`ModelCatalogService`, `ParallelModelDownloader`) for catalog lookup and multi-stream GGUF asset downloads. |
| `InstantAIGate.Server` | ASP.NET Core 10 SignalR host (`/hub/gateway`), RAM-only Claim-Check attachment endpoint (`POST /api/attachments`), RBAC middleware, configurable transport and attachment options, startup/download/telemetry/cleanup background workers, health probes, and Blazor WASM dashboard hosting. |
| `InstantAIGate.Client` | Official .NET 10 SDK: shared `IGatewayConnection`, `IGatewayConnectionPool`, `ScopedModelGatewayConnection`, `IGatewayAttachmentClient`, `IChatClient` / `IChatClientFactory`, `IChatDiagnosticsClient`, `IChatMapReduceClient`, `IChatContextSurgery`, `IGatewayEmbeddingClient`, `IGatewayTelemetryClient`, `IGatewayStatusWatcher`, and pluggable `IChatContextStrategy` implementations. |
| `InstantAIGate.Client.Imaging` | Optional SkiaSharp-backed multimodal image preparation and context-budget compression extension (`IImageContextCompressor`, `SkiaImageContextCompressor`, `Original` / `High` / `Balanced` / `Compact` presets, Zero-Mutation default). |
| `InstantAIGate.Cli` | Reference interactive CLI (`Spectre.Console`) supporting both local in-process engine execution and remote gateway control. |
| `InstantAIGate.Dashboard` | *(Experimental)* Blazor WebAssembly Control Plane UI for live hardware, VRAM pool, session, and native log inspection. |

## Prebuilt Releases & Cryptographic Verification

Self-contained server binaries (`instant-ai-gate-{version}-win-x64.zip`) are published directly in **GitHub Releases** with precompiled `llama.cpp` / `ggml` / `mtmd` native backends and the four required app-local Microsoft CRT DLLs bundled inside — ready to run on clean Windows x64 hosts without installing the .NET runtime, CUDA, or the VC++ Redistributable.

### Signed Release Artifacts
Release packages are built declaratively from `instancium.publish.json` and cryptographically signed via the Instancium Trust release chain:
- Every release includes a signed `manifest.json` and detached Ed25519 signature (`manifest.sig`) pinning SHA-256 digests and exact file sizes for all release archives.
- Signatures establish end-to-end artifact authenticity for upcoming **Instancium Installer** automated verification and offline security audits.

## Native Runtimes, Microsoft CRT & Independent Rebuild

InstantAIGate interfaces directly with compiled `llama.cpp` (`v0.4.0`), `ggml`, and `mtmd` libraries stored in `src/InstantAIGate.Native/runtimes/`.

### Why App-Local Microsoft Visual C++ Runtime (CRT) DLLs Are Bundled (Windows x64)
On Windows x64, `llama.dll`, `mtmd.dll`, and the dynamically loaded `ggml*.dll` plugins are compiled with MSVC and depend on the Microsoft C++ runtime at DLL load time. To guarantee out-of-the-box execution on **clean Windows x64 machines and CPU-only hosts** (without requiring operators or end users to pre-install a system-wide VC++ Redistributable), InstantAIGate ships **exactly four** unmodified Microsoft CRT libraries app-local alongside the native binaries:

- `vcruntime140.dll`
- `vcruntime140_1.dll`
- `msvcp140.dll`
- `concrt140.dll`

Additional portability guarantees:
- **Dynamic Backends (`GGML_BACKEND_DL=ON` + `GGML_CPU_ALL_VARIANTS=ON`):** Vulkan (`ggml-vulkan.dll`) and CPU ISA variants (`ggml-cpu-*.dll`) load dynamically as plugins. `vulkan-1.dll` is **never** bundled — it always comes from the host GPU driver. On CPU-only hosts without Vulkan drivers, the engine seamlessly skips Vulkan and selects the fastest supported CPU backend without crashing.
- **No OpenMP Redistributable (`GGML_OPENMP=OFF`):** `llama.cpp` uses its built-in thread pool, avoiding `vcomp140.dll`.

### Why `docs/msvc-crt-manifest.md` Contains SHA-256 Hashes & Signature Metadata
- **Verification Manifest:** [`docs/msvc-crt-manifest.md`](docs/msvc-crt-manifest.md)
- **Why this manifest exists:** Modern Microsoft Visual Studio / MSVC redistributables (`14.4x+` / `14.5x+`) sign CRT DLLs via **Windows Catalog signatures (`.cat`)** registered in the build machine's OS catalog store rather than embedded Authenticode signatures. When those unmodified DLLs are deployed app-local onto a clean machine that does not have Visual Studio or the VC++ Redistributable installed, `Get-AuthenticodeSignature` may report `NotSigned` simply because the local machine lacks the `.cat` catalog (the Windows loader does not require signatures to load app-local DLLs).
- **Auditability:** During packaging, `deploy-msvc-crt.ps1` enforces a fail-fast gate on the build machine — verifying source/destination SHA-256 equality and a `Valid` Microsoft signature (`Authenticode` or `Catalog`, `O=Microsoft Corporation`) — and records the exact MSVC redist version, file versions, signature types, and **SHA-256 hashes** in [`docs/msvc-crt-manifest.md`](docs/msvc-crt-manifest.md) so downstream teams can independently verify byte-for-byte integrity.

### Independent Native Rebuild Notice
> **Build From Source:** You do not have to trust prebuilt native drivers or bundled CRT binaries. You can independently compile `llama.cpp` / `ggml` / `mtmd` and re-deploy/verify the Microsoft CRT DLLs from your own Visual Studio installation using the scripts and step-by-step guide in [`src/InstantAIGate.Native/runtimes/README.md`](src/InstantAIGate.Native/runtimes/README.md).

Quick summary:
- **Windows (`win-x64`):** Run `.\build\deploy-msvc-crt.ps1` followed by `.\build\start.ps1` from `src/InstantAIGate.Native/runtimes/`. Artifacts are deployed directly to `runtimes/win-x64/` and the manifest is updated in `docs/msvc-crt-manifest.md`.
- **Linux (`linux-x64`):** Run `./build/start.sh` from `src/InstantAIGate.Native/runtimes/` (requires Docker / Docker Compose).

## Client Integration & Protocol Contract

The complete SignalR + HTTP Claim-Check wire contract, SDK usage guide, configuration reference, and recovery patterns are documented in the [**Client Integration Guide**](docs/client_integration_guide.md).

| &nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;Package&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp; | Purpose | When to Use |
| --- | --- | --- |
| **InstantAIGate.Core**<br/>[![InstantAIGate.Core NuGet](https://img.shields.io/nuget/v/InstantAIGate.Core?style=for-the-badge&logo=nuget&logoColor=white)](https://www.nuget.org/packages/InstantAIGate.Core/) | **Contracts & DTOs.** Strongly-typed DTOs (`InstantAIGate.Core.Dtos.*`), exceptions (`ContextOverflowException`, `GatewayOperationException`), and hub contracts (`IGatewayHub`, `IGatewayHubAdmin`). | Use when building a custom SignalR transport layer or Control Plane (`IGatewayHubAdmin`) tooling without SDK abstractions. |
| **InstantAIGate.Client**<br/>[![InstantAIGate.Client NuGet](https://img.shields.io/nuget/v/InstantAIGate.Client?style=for-the-badge&logo=nuget&logoColor=white)](https://www.nuget.org/packages/InstantAIGate.Client/) | **Official .NET 10 SDK.** Built on `InstantAIGate.Core`; provides shared SignalR connection management, connection pooling, model multiplexing, HTTP Claim-Check attachments, pluggable KV-cache strategies, verified context surgery, turn diagnostics, and checkpointed Map-Reduce orchestration. | Use in .NET applications for immediate, production-ready Data Plane integration (`services.AddInstantAIGateClient(...)`). |
| **InstantAIGate.Client.Imaging**<br/>[![InstantAIGate.Client.Imaging NuGet](https://img.shields.io/nuget/v/InstantAIGate.Client.Imaging?style=for-the-badge&logo=nuget&logoColor=white)](https://www.nuget.org/packages/InstantAIGate.Client.Imaging/) | **Optional Imaging Extension.** SkiaSharp-backed vision-token budget image compressor (`Original` / `High` / `Balanced` / `Compact` presets, Zero-Mutation default). | Add alongside `InstantAIGate.Client` in VLM applications that need automatic context-budget image resizing before Claim-Check upload. |
| **@instancium/ai-gate**<br/>![npm Roadmap](https://img.shields.io/badge/npm-Roadmap-B45309?style=for-the-badge&logo=npm&logoColor=white) | **TypeScript / JavaScript SDK (Planned).** Built on `@microsoft/signalr`; mirrors Data Plane contracts, Claim-Check uploads, async-iterable streaming, embeddings, and KV-cache context strategies. | Use in Node.js backends, BFF services, and browser-based web apps or dashboards once the `2.0` wire contract is frozen. |
| **instant-ai-gate-client**<br/>![PyPI Roadmap](https://img.shields.io/badge/PyPI-Roadmap-B45309?style=for-the-badge&logo=pypi&logoColor=white) | **Python SDK (Planned).** `asyncio`-native SignalR + HTTP client with typed multimodal models, explicit KV-cache strategies, streaming generators, and native embeddings. | Use in Python AI/ML pipelines, RAG workflows, agent orchestrators, and enterprise data-science backends once the `2.0` wire contract is frozen. |

#### What `InstantAIGate.Client` Provides
- **Shared Transport, Pooling & Model Multiplexing:** `IGatewayConnection` (push-fed readiness gating), `IGatewayConnectionPool` (isolated connections for parallel workloads), and `ScopedModelGatewayConnection` (multiplexing multiple loaded models over one shared SignalR socket).
- **Claim-Check Attachments (`IGatewayAttachmentClient`):** Uploads raw bytes or streams to RAM-only `POST /api/attachments` and prepares lightweight `AttachmentRefContent` parts (`PrepareMessageAsync`) with optional `InlineAttachmentThresholdBytes` fallback.
- **Chat, Streaming & Turn Diagnostics (`IChatClient` / `IChatDiagnosticsClient`):** Multimodal `ChatMessage` and plain-string extensions, graceful server-side `CancelGeneration`, concurrent multi-session multiplexing, per-turn `FinishReason`, and post-turn `PastTokens`.
- **Context Surgery & Checkpointed Map-Reduce (`IChatContextSurgery` / `IChatMapReduceClient`):** Verified `TrimAsync` (`Shift` on CPU, `RollbackRedecode` on FlashAttention / GPU), `CompactAsync`, `NukeAsync`, and declarative prefix-pinned Map-Reduce with automatic session-loss recovery.
- **Pluggable KV-Cache Strategies (`IChatContextStrategy` + `PrefixWarmedSessionGuard`):** `Stateless`, `MeasuredStateless`, `Conversational`, `Checkpointed`, and `TokenLedger` strategies plus turn-0 system prefix pinning.
- **Embeddings & Telemetry (`IGatewayEmbeddingClient` / `IGatewayTelemetryClient` / `IGatewayStatusWatcher`):** Sequential and bounded-parallel embeddings (`EmbedBatchParallelAsync`) with fail-fast dimension validation, read-only Data Plane inspection, push status watching (`WatchStatusAsync`), plus opt-in Admin Plane diagnostics and download progress streams.

### Hardware Acceleration & Cross-Platform Execution

Powered by `llama.cpp` with native **Vulkan** backend integration, InstantAIGate avoids proprietary GPU lock-in:

- **NVIDIA GPUs:** GeForce, Quadro, Tesla (via Vulkan ICD)
- **AMD Radeon GPUs:** RX series, Vega, RDNA architectures
- **Intel Arc & Integrated Graphics:** Xe architecture
- **CPU Fallback:** Full support on CPU-only environments via dynamically selected `ggml-cpu-*.dll` / `.so` backends.

| Platform | Architecture | Native Runtime Path |
| --- | --- | --- |
| Windows | x64 | `src/InstantAIGate.Native/runtimes/win-x64/*.dll` |
| Linux | x64 | `src/InstantAIGate.Native/runtimes/linux-x64/*.so*` |

## Deployment

- **Prebuilt Binary Archive:** Download the signed self-contained archive from GitHub Releases, configure `appsettings.json`, and run `InstantAIGate.Server.exe`.
- **Windows Service:** Install/uninstall scripts in `deploy/windows-service/` (also copied to server publish output).
- **Docker:** `Dockerfile` and `docker-compose.yml` in `deploy/docker/` for containerized Linux deployment.
- **From Source:** `dotnet publish src/InstantAIGate.Server/InstantAIGate.Server.csproj -c Release -r win-x64 --self-contained true` (or `linux-x64`).

## Versioning & Stability Policy

InstantAIGate follows a pragmatic variant of [Semantic Versioning](https://semver.org/).

### Pre-2.0 Status
Until version `2.0.0` is released, the public API and wire contract are not frozen. Breaking changes to SignalR hub methods or the native boundary may be introduced in **minor** releases. The `1.x` line is a stabilization track.

| Segment | Meaning |
| --- | --- |
| **Major** (`2.x.y`) | Reserved for the first stable release (`2.0.0`) and subsequent fundamental architectural shifts. |
| **Minor** (`x.Y.0`) | New features and behavioral changes that **may affect client applications**. Review the Integration Guide before upgrading. |
| **Patch** (`x.y.Z`) | Bug fixes that **do not alter integration rules**. Existing DTOs retain their shape. Safe to upgrade. |

The NuGet packages **`InstantAIGate.Core`**, **`InstantAIGate.Client`**, and **`InstantAIGate.Client.Imaging`** are versioned and released together as the primary stability boundary for downstream .NET consumers.

## License & Trademark

Copyright (c) 2026 Instancium™ ([https://instancium.com](https://instancium.com)). All rights reserved.

### Source Code License
This project's source code is licensed under the **Apache License 2.0**. See [`LICENSE.txt`](LICENSE.txt) for the full text.

### Third-Party Dependencies
For a comprehensive list of dependencies, native runtimes, app-local Microsoft CRT notices, and model licenses, refer to [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md).

### Branding & Trademark
The "InstantAIGate" name, logos, and branding assets (in `media/`) are the exclusive property of Instancium and are licensed under [CC BY-NC-ND 4.0](https://creativecommons.org/licenses/by-nc-nd/4.0/). They may be used solely to refer to this original project without modification or commercial implication.