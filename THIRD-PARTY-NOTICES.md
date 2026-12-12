# Third-Party Notices & Licenses

This project uses third-party software components. Below is a comprehensive list of these components, their licenses, and where to find their original license terms.

## 1. Native Inference Runtime & System Dependencies

| Component | License | Source / Notes |
| --- | --- | --- |
| [llama.cpp](https://github.com/ggml-org/llama.cpp) | MIT | Core C++ inference engine (`v0.4.0`). Compiled as native shared libraries (`llama.dll` / `libllama.so`) and consumed via P/Invoke from `InstantAIGate.Native`. |
| [ggml](https://github.com/ggml-org/ggml) | MIT | Tensor library and dynamically loaded hardware backends (`ggml`, `ggml-base`, `ggml-cpu-*`, `ggml-vulkan`). |
| [mtmd](https://github.com/ggml-org/llama.cpp/tree/master/tools/mtmd) | MIT | Multi-modal (vision / audio) decoder built on top of `llama.cpp`. Used for Qwen-VL projector evaluation. |
| Microsoft Visual C++ Runtime (App-Local CRT, Windows x64) | Microsoft Software License Terms (Visual Studio / VC++ Redistributable) | Four redistributable runtime DLLs (`vcruntime140.dll`, `vcruntime140_1.dll`, `msvcp140.dll`, `concrt140.dll`) bundled app-local alongside the Windows x64 native binaries so InstantAIGate can execute out-of-the-box on clean Windows x64 and CPU-only hosts without requiring a system-wide VC++ Redistributable installation. Exact versions, build-machine Microsoft signature verification (`Authenticode` / `Catalog`), and SHA-256 checksums are recorded in [`docs/msvc-crt-manifest.md`](docs/msvc-crt-manifest.md). |

> **Independent Native Rebuild Notice:** Users and security teams who prefer not to use prebuilt native binaries can independently compile `llama.cpp` / `ggml` / `mtmd` and re-deploy/verify the Microsoft CRT DLLs from their own Visual Studio installation by following [`src/InstantAIGate.Native/runtimes/README.md`](src/InstantAIGate.Native/runtimes/README.md).

## 2. Supported Model Weights

| Component | License | Source / Notes |
| --- | --- | --- |
| [Qwen](https://huggingface.co/Qwen) (`Qwen3`, `Qwen3-VL`, `Qwen3-Embedding`) | Apache 2.0 | InstantAIGate is purpose-built and tuned for the Qwen family of text, vision-language, and embedding models. Model weights are downloaded directly from Hugging Face or ModelScope under the permissive Apache 2.0 license. We gratefully acknowledge the Qwen team's mission to democratize artificial intelligence. |

## 3. .NET Ecosystem Libraries

| Component | License | Usage |
| --- | --- | --- |
| Microsoft.AspNetCore.* | MIT | ASP.NET Core runtime, SignalR server/client, Blazor WebAssembly (`Microsoft.AspNetCore.Components.WebAssembly`), Health Checks, Authorization, Mvc.Testing |
| Microsoft.Extensions.* | MIT | Logging, Options, Hosting, Http, DependencyInjection, Configuration, TimeProvider, TimeProvider.Testing |
| Microsoft.Extensions.Hosting.WindowsServices | MIT | Windows Service integration for the gateway runtime |

## 4. Client-Side & Optional Extension Libraries

| Component | License | Source / Notes |
| --- | --- | --- |
| [Spectre.Console](https://github.com/spectreconsole/spectre.console) | MIT | Rich terminal UI framework used by the reference CLI client (`InstantAIGate.Cli`). |
| [SkiaSharp](https://github.com/mono/SkiaSharp) | MIT | Cross-platform 2D graphics library (`3.119.1`) used exclusively by the optional `InstantAIGate.Client.Imaging` extension package for raster decoding, proportional downscaling, and JPEG encoding. Includes native Google Skia bindings (BSD 3-Clause). |

## 5. Testing Libraries

| Component | License | Source / Notes |
| --- | --- | --- |
| [xUnit](https://github.com/xunit/xunit) | Apache 2.0 | Primary unit and integration testing framework. |
| [Moq](https://github.com/moq/moq4) | BSD 3-Clause | Mocking framework for unit tests. |
| [coverlet](https://github.com/coverlet-oss/coverlet) | MIT | Cross-platform code coverage collector. |

## License Texts and Acknowledgements

### .NET Foundation & Microsoft Libraries
The .NET runtime, ASP.NET Core, Blazor WebAssembly, and `Microsoft.Extensions.*` libraries are licensed under the MIT License by the .NET Foundation.

### Microsoft Visual C++ Runtime (App-Local CRT)
Copyright (c) Microsoft Corporation. All rights reserved. The app-local Windows x64 runtime libraries (`vcruntime140.dll`, `vcruntime140_1.dll`, `msvcp140.dll`, `concrt140.dll`) are redistributed unmodified from an official Microsoft Visual Studio / VC++ Redistributable installation in accordance with the Microsoft Software License Terms for Visual Studio. Cryptographic hashes (SHA-256) and Microsoft signature validation metadata observed during packaging are published in [`docs/msvc-crt-manifest.md`](docs/msvc-crt-manifest.md).

### llama.cpp, ggml & mtmd
Copyright (c) 2023–2026 Georgi Gerganov and contributors. Licensed under the MIT License.

### Qwen Model Family
Copyright (c) Alibaba Cloud. The Qwen model weights used by InstantAIGate are released under the Apache License 2.0.

### SkiaSharp & Skia
SkiaSharp is Copyright (c) Microsoft Corporation and contributors, licensed under the MIT License. The underlying Skia graphics engine is Copyright (c) Google Inc., licensed under the BSD 3-Clause License.

### Spectre.Console, xUnit, Moq, coverlet
These libraries are distributed under their respective open-source licenses (MIT, Apache 2.0, BSD 3-Clause).