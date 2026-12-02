# InstantAIGate Native Runtimes

This directory contains the build scripts, precompiled native libraries, and runtime initialization helpers for the `llama.cpp` inference engine.

## Version

- **Source**: [ggml-org/llama.cpp](https://github.com/ggml-org/llama.cpp)
- **Release Tag**: `v0.4.0` (pinned to prevent C ABI / P/Invoke struct layout drift)

## Directory Structure

```text
runtimes/
├── build/                 # Windows/Linux build scripts, CRT delivery script, Dockerfile, docker-compose.yml
├── llama.cpp/             # Local llama.cpp source checkout (git-ignored, auto-cloned by start.ps1)
├── win-x64/               # Precompiled Windows x64 .dll libraries + 4 app-local MSVC CRT .dlls
├── linux-x64/             # Precompiled Linux x64 .so libraries and symlinks
└── setup-symlinks.sh      # Standalone SONAME symlink reconstruction script for Linux
```

## Build Instructions

### Windows (x64)

**Prerequisites**: CMake, Git, Visual Studio / Build Tools with MSVC C++ redistributable components, and the Vulkan SDK.

Run the scripts in order from `runtimes/`:

1. **Deploy and verify app-local MSVC CRT DLLs**:
   ```powershell
   .\build\deploy-msvc-crt.ps1
   ```
   - Auto-detects the newest installed MSVC redistributable via `vswhere.exe` (version-agnostic across `Microsoft.VC*.CRT`; supports explicit `-RedistRoot` or `-CrtDir` overrides).
   - Copies only the 4 required runtime libraries (`vcruntime140.dll`, `vcruntime140_1.dll`, `msvcp140.dll`, `concrt140.dll`) into `win-x64/` so end users do not need a system-wide VC++ Redistributable install.
   - Enforces fail-fast verification: source/destination SHA-256 equality and valid Microsoft Windows signature (`Authenticode` or `Catalog`).
   - Writes the verification manifest to `<repo-root>/docs/msvc-crt-manifest.md` (override with `-ManifestPath`).

2. **Build and deploy portable `llama.cpp` DLLs**:
   ```powershell
   .\build\start.ps1
   ```
   - Clones `ggml-org/llama.cpp` into `runtimes/llama.cpp` (if missing), checks out `v0.4.0`, and performs a clean out-of-tree Release build in `%TEMP%\inst-llama-build`.
   - Uses portable x64 CMake flags:
     - `GGML_BACKEND_DL=ON` + `GGML_VULKAN=1`: builds Vulkan and CPU backends as dynamically loaded plugins so machines without GPU drivers (`vulkan-1.dll`) fall back to CPU without crashing.
     - `GGML_NATIVE=OFF` + `GGML_CPU_ALL_VARIANTS=ON`: avoids build-host-only instructions (e.g. AVX-512) while letting `ggml` select the fastest supported CPU variant at runtime.
     - `GGML_OPENMP=OFF`: uses `llama.cpp`'s built-in thread pool to avoid shipping `vcomp140.dll`.
     - `LLAMA_BUILD_TOOLS=ON` (CLI, server, app, examples, and tests disabled): produces `mtmd.dll` for multimodal support without shipping `.exe` binaries.
   - Replaces only `llama.dll`, `mtmd.dll`, and `ggml*.dll` in `win-x64/` (preserving the 4 MSVC CRT DLLs).
   - Enforces fail-fast guards: rejects `vulkan-1.dll` in output and verifies presence of `llama.dll`, `ggml.dll`, `ggml-base.dll`, `mtmd.dll`, `ggml-vulkan.dll`, and at least one `ggml-cpu-*.dll` variant.

#### Verification & Compliance

- [MSVC CRT App-Local Verification Manifest](../../../docs/msvc-crt-manifest.md) — SHA-256 checksums, file versions, and Microsoft signature types recorded on the build machine.

### Linux (x64)

1. Ensure Docker and Docker Compose are installed.
2. Execute the build script:
   ```bash
   chmod +x build/start.sh
   ./build/start.sh
   ```
   *The script builds the Docker image, compiles the libraries, and extracts them to `linux-x64/native`. Artifacts are packed into a `.tar` file inside the container to preserve symlinks across the Docker/host boundary.*

## Symlink Strategy (Linux)

To prevent duplicate physical files and MSBuild symlink resolution issues, we employ a hybrid strategy:

1. **Docker Extraction**: `start.sh` uses `tar` to extract artifacts so symlinks in `linux-x64` are preserved rather than duplicated as physical files.
2. **MSBuild Configuration**: `InstantAIGate.Native.csproj` copies only the base `.so` files to the output directory and preserves `setup-symlinks.sh`.
3. **Runtime Initialization**:
   - **During Publish**: An MSBuild post-build target dynamically generates the required `.so.0` symlinks in the final application output directory.
   - **Air-Gapped / Containerized**: `setup-symlinks.sh` can be executed prior to application startup to reconstruct the necessary `SONAME` symlinks dynamically based on the deployed base files.

## Deployment

Native artifacts (and `setup-symlinks.sh` on Linux) are copied to the application output during the .NET build process. `InstantAIGate.Native.csproj` filters native assets by target operating system (`win-x64` or `linux-x64`).