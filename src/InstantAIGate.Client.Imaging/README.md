# InstantAIGate.Client.Imaging

Optional SkiaSharp-backed multimodal image preparation and context-budget compression extension for `InstantAIGate.Client`.

## Why a Separate Package

`InstantAIGate.Client` stays completely free of native graphics dependencies so text-only and embedding consumers never pull SkiaSharp native assets. Applications sending high-resolution raster images to Vision-Language Models (`Qwen3-VL`, `Qwen2-VL`, etc.) opt in explicitly by installing `InstantAIGate.Client.Imaging`.

## Key Features

- **Zero-Mutation Default:** `ImageContextCompressionOptions.Mode` defaults to `ImageCompressionMode.None`. Source bytes are returned verbatim (exact array reference) unless compression is explicitly enabled, and images that already satisfy token, edge, and byte budgets skip re-encoding (`AlreadyWithinBudget`).
- **Vision-Patch Token Budgeting:** Estimates vision encoder patch tokens (`PatchSize = 28` by default) and splits the configured `MaxContextFraction` evenly across all images attached to a single turn (`ImageCountInTurn`).
- **Named Presets:** Ready-to-use profiles via `ImageContextCompressionOptions.FromPreset(...)`:

| Preset | Mode | MaxContextFraction | MaxDimensionPx | JPEG Quality Range | MaxPayloadBytes |
| --- | --- | --- | --- | --- | --- |
| `Original` | `None` | — | — | Verbatim | Verbatim |
| `High` | `FitToContextBudget` | `0.45` | `2048` | `90 -> 72` | `2 MiB` |
| `Balanced` | `FitToContextBudget` | `0.33` | `1568` | `82 -> 58` | `1.5 MiB` |
| `Compact` | `FitToContextBudget` | `0.20` | `1024` | `72 -> 48` | `768 KiB` |

- **Aspect-Preserving Stepped Downscaling:** Uses linear mipmap sampling (`SKSamplingOptions`) and steps down JPEG quality before shrinking dimensions proportionally down to `MinDimensionPx`.
- **Transparent Telemetry (`ImageContextCompressionResult`):** Reports exact original vs. final dimensions, payload bytes, applied JPEG quality, estimated vision tokens, allocated token budget, and a machine-readable `Reason` code (`ModeDisabled`, `AlreadyWithinBudget`, `CompressedToBudget`, or `CompressedToMinimumBounds`).

## Quick Start

```bash
dotnet add package InstantAIGate.Client
dotnet add package InstantAIGate.Client.Imaging
```

### Dependency Injection Registration

```csharp
using InstantAIGate.Client.DependencyInjection;
using InstantAIGate.Client.Imaging.DependencyInjection;

builder.Services.AddInstantAIGateClient(options =>
{
    options.BaseUrl = "http://localhost:5000";
    options.ApiKey = builder.Configuration["Gateway:ApiKey"]!;
});

builder.Services.AddInstantAIGateImaging();
```

### Preparing an Image for Claim-Check Multimodal Inference

```csharp
using InstantAIGate.Client.Attachments;
using InstantAIGate.Client.Chat;
using InstantAIGate.Client.Imaging;
using InstantAIGate.Core.Dtos.Inference;

byte[] rawPng = await File.ReadAllBytesAsync("architecture.png", ct);

ImageContextCompressionResult prepared = imageCompressor.Compress(
    new ImageContextCompressionRequest(
        ImageBytes: rawPng,
        MediaType: "image/png",
        ContextWindowTokens: 8192,
        ImageCountInTurn: 1,
        Options: ImageContextCompressionOptions.FromPreset(ImageCompressionPreset.Balanced)));

// Upload via HTTP Claim-Check (POST /api/attachments) and build a lightweight SignalR ChatMessage:
ChatMessage message = await attachmentClient.PrepareMessageAsync(
    role: "user",
    text: "Explain the components shown in this architecture diagram.",
    attachments: [new BinaryAttachment(prepared.Data, prepared.MediaType)],
    cancellationToken: ct);

string answer = await chatClient.CompleteAsync(message, ct);
```

## Third-Party Dependency

Uses [SkiaSharp](https://github.com/mono/SkiaSharp) (MIT License) for cross-platform raster decoding, proportional downscaling, and JPEG encoding.

## License

Licensed under the Apache License 2.0. See `LICENSE.txt` for details.