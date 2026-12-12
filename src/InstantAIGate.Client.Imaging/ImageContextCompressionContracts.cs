namespace InstantAIGate.Client.Imaging;

using System;

/// <summary>
/// Controls whether multimodal images are passed through verbatim or compressed to fit a context budget.
/// </summary>
public enum ImageCompressionMode
{
    /// <summary>Zero-mutation pass-through: return original bytes untouched without re-encoding.</summary>
    None = 0,

    /// <summary>Downscale and re-encode to JPEG until the image fits token, VRAM, and payload budgets.</summary>
    FitToContextBudget = 1
}

/// <summary>
/// Named quality and context-budget profiles for multimodal image preparation.
/// </summary>
public enum ImageCompressionPreset
{
    /// <summary>Explicitly configured custom options.</summary>
    Custom = 0,

    /// <summary>Disables compression and sends original image bytes verbatim.</summary>
    Original = 1,

    /// <summary>High visual fidelity occupying up to 45% of the context window (capped at 2,304 tokens/image).</summary>
    High = 2,

    /// <summary>Balanced detail and token footprint occupying up to 33% of the context window (capped at 1,536 tokens/image).</summary>
    Balanced = 3,

    /// <summary>Aggressive token savings occupying up to 20% of the context window (capped at 1,024 tokens/image).</summary>
    Compact = 4
}

/// <summary>
/// Parameterized configuration for budget-aware multimodal image compression.
/// WHY ZERO-MUTATION DEFAULT: <see cref="Mode"/> defaults to <see cref="ImageCompressionMode.None"/>
/// so no image is silently altered unless explicitly enabled by the consumer.
/// </summary>
public sealed class ImageContextCompressionOptions
{
    /// <summary>
    /// Gets or sets the compression mode (<see cref="ImageCompressionMode.None"/> by default).
    /// </summary>
    public ImageCompressionMode Mode { get; set; } = ImageCompressionMode.None;

    /// <summary>
    /// Gets or sets the maximum fraction of the context window allocated to images in one turn.
    /// When multiple images are attached to one turn, this budget is divided evenly across them.
    /// </summary>
    public double MaxContextFraction { get; set; } = 0.33;

    /// <summary>
    /// Gets or sets an optional absolute upper bound on vision tokens allocated per image.
    /// WHY CAP: large context windows (16K, 32K, 64K) increase KV-cache VRAM pressure; without
    /// a per-image cap, a fixed <see cref="MaxContextFraction"/> paradoxically grows vision
    /// scratchpad allocations right when free VRAM is smallest.
    /// </summary>
    public int? MaxTokenBudgetPerImage { get; set; }

    /// <summary>
    /// Gets or sets the baseline free GPU VRAM reserve in megabytes left untouched when
    /// <see cref="ImageContextCompressionRequest.AvailableVramBytes"/> is supplied. Defaults to 384 MB.
    /// </summary>
    public int MinFreeVramMbForVision { get; set; } = 384;

    /// <summary>
    /// Gets or sets the estimated vision encoder scratchpad cost in megabytes per 1,000 vision
    /// tokens when scaling budgets against <see cref="ImageContextCompressionRequest.AvailableVramBytes"/>.
    /// Set to <c>0</c> to disable VRAM-based token throttling. Defaults to 256 MB.
    /// </summary>
    public int VisionVramMbPer1000Tokens { get; set; } = 256;

    /// <summary>
    /// Gets or sets the initial JPEG quality (1..100).
    /// </summary>
    public int InitialJpegQuality { get; set; } = 82;

    /// <summary>
    /// Gets or sets the minimum JPEG quality floor (1..<see cref="InitialJpegQuality"/>).
    /// </summary>
    public int MinJpegQuality { get; set; } = 58;

    /// <summary>
    /// Gets or sets the quality step size between encoding attempts.
    /// </summary>
    public int QualityStep { get; set; } = 6;

    /// <summary>
    /// Gets or sets the vision encoder patch size in pixels (default 28 for Qwen3-VL / Qwen2-VL).
    /// </summary>
    public int PatchSize { get; set; } = 28;

    /// <summary>
    /// Gets or sets the ceiling for the longest image edge in pixels.
    /// </summary>
    public int MaxDimensionPx { get; set; } = 1568;

    /// <summary>
    /// Gets or sets the minimum dimension floor in pixels during iterative downscaling.
    /// </summary>
    public int MinDimensionPx { get; set; } = 224;

    /// <summary>
    /// Gets or sets the maximum encoded payload size in bytes.
    /// </summary>
    public long MaxPayloadBytes { get; set; } = 1_572_864;

    /// <summary>
    /// Gets or sets the minimum per-image token budget floor.
    /// </summary>
    public int MinTokenBudgetPerImage { get; set; } = 64;

    /// <summary>
    /// Creates an <see cref="ImageContextCompressionOptions"/> instance pre-populated for a named preset.
    /// </summary>
    /// <param name="preset">Target preset profile.</param>
    /// <returns>A validated options instance.</returns>
    public static ImageContextCompressionOptions FromPreset(ImageCompressionPreset preset)
    {
        ImageContextCompressionOptions options = preset switch
        {
            ImageCompressionPreset.Original => new ImageContextCompressionOptions
            {
                Mode = ImageCompressionMode.None
            },
            ImageCompressionPreset.High => new ImageContextCompressionOptions
            {
                Mode = ImageCompressionMode.FitToContextBudget,
                MaxContextFraction = 0.45,
                MaxTokenBudgetPerImage = 2304,
                InitialJpegQuality = 90,
                MinJpegQuality = 72,
                QualityStep = 6,
                MaxDimensionPx = 2048,
                MaxPayloadBytes = 2_097_152
            },
            ImageCompressionPreset.Balanced => new ImageContextCompressionOptions
            {
                Mode = ImageCompressionMode.FitToContextBudget,
                MaxContextFraction = 0.33,
                MaxTokenBudgetPerImage = 1536,
                InitialJpegQuality = 82,
                MinJpegQuality = 58,
                QualityStep = 6,
                MaxDimensionPx = 1568,
                MaxPayloadBytes = 1_572_864
            },
            ImageCompressionPreset.Compact => new ImageContextCompressionOptions
            {
                Mode = ImageCompressionMode.FitToContextBudget,
                MaxContextFraction = 0.20,
                MaxTokenBudgetPerImage = 1024,
                InitialJpegQuality = 72,
                MinJpegQuality = 48,
                QualityStep = 6,
                MaxDimensionPx = 1024,
                MaxPayloadBytes = 786_432
            },
            _ => new ImageContextCompressionOptions()
        };
        options.Validate();
        return options;
    }

    /// <summary>
    /// Validates all option bounds so misconfiguration fails fast at startup or call time.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when any parameter is outside valid bounds.</exception>
    public void Validate()
    {
        if (!Enum.IsDefined(Mode))
        {
            throw new InvalidOperationException($"Unsupported ImageCompressionMode '{Mode}'.");
        }

        if (double.IsNaN(MaxContextFraction) || double.IsInfinity(MaxContextFraction)
            || MaxContextFraction <= 0.0 || MaxContextFraction > 0.90)
        {
            throw new InvalidOperationException("MaxContextFraction must be in (0.0, 0.90].");
        }

        if (MaxTokenBudgetPerImage is <= 0)
        {
            throw new InvalidOperationException("MaxTokenBudgetPerImage must be positive when specified.");
        }

        if (MinFreeVramMbForVision < 0)
        {
            throw new InvalidOperationException("MinFreeVramMbForVision must not be negative.");
        }

        if (VisionVramMbPer1000Tokens < 0)
        {
            throw new InvalidOperationException("VisionVramMbPer1000Tokens must not be negative.");
        }

        if (InitialJpegQuality < 1 || InitialJpegQuality > 100)
        {
            throw new InvalidOperationException("InitialJpegQuality must be between 1 and 100.");
        }

        if (MinJpegQuality < 1 || MinJpegQuality > InitialJpegQuality)
        {
            throw new InvalidOperationException("MinJpegQuality must be between 1 and InitialJpegQuality.");
        }

        if (QualityStep < 1 || QualityStep > 50)
        {
            throw new InvalidOperationException("QualityStep must be between 1 and 50.");
        }

        if (PatchSize < 8 || PatchSize > 128)
        {
            throw new InvalidOperationException("PatchSize must be between 8 and 128.");
        }

        if (MaxDimensionPx < PatchSize)
        {
            throw new InvalidOperationException("MaxDimensionPx must be at least PatchSize.");
        }

        if (MinDimensionPx < PatchSize || MinDimensionPx > MaxDimensionPx)
        {
            throw new InvalidOperationException("MinDimensionPx must be between PatchSize and MaxDimensionPx.");
        }

        if (MaxPayloadBytes < 4096)
        {
            throw new InvalidOperationException("MaxPayloadBytes must be at least 4096 bytes.");
        }

        if (MinTokenBudgetPerImage < 1)
        {
            throw new InvalidOperationException("MinTokenBudgetPerImage must be at least 1.");
        }
    }
}

/// <summary>
/// Input parameters for <see cref="IImageContextCompressor"/>.
/// </summary>
/// <param name="ImageBytes">Source image bytes.</param>
/// <param name="MediaType">Source MIME media type.</param>
/// <param name="ContextWindowTokens">Model context window size in tokens.</param>
/// <param name="ImageCountInTurn">Number of images sharing the turn budget.</param>
/// <param name="Options">Validated compression policy.</param>
/// <param name="AvailableVramBytes">
/// Optional live free GPU VRAM reported by gateway headroom telemetry (for example
/// <c>IGatewayTelemetryClient.GetResourceHeadroomAsync</c>). When supplied in
/// <see cref="ImageCompressionMode.FitToContextBudget"/> mode, the per-image token budget is
/// additionally bounded to fit the remaining VRAM headroom. Ignored in <see cref="ImageCompressionMode.None"/> mode.
/// </param>
public sealed record ImageContextCompressionRequest(
    byte[] ImageBytes,
    string MediaType,
    int ContextWindowTokens,
    int ImageCountInTurn,
    ImageContextCompressionOptions Options,
    long? AvailableVramBytes = null);

/// <summary>
/// Transparent result returned by <see cref="IImageContextCompressor"/> reporting exact original
/// versus final dimensions, payload bytes, JPEG quality, and estimated vision token cost.
/// </summary>
/// <param name="Data">Output image bytes (exact original array reference when unmodified).</param>
/// <param name="MediaType">Output MIME media type (<c>image/jpeg</c> when re-encoded, otherwise original).</param>
/// <param name="WasCompressed"><c>true</c> when scaled or re-encoded; <c>false</c> when passed through verbatim.</param>
/// <param name="OriginalWidth">Source width in pixels (0 if header inspection was unavailable in <c>None</c> mode).</param>
/// <param name="OriginalHeight">Source height in pixels (0 if header inspection was unavailable in <c>None</c> mode).</param>
/// <param name="FinalWidth">Output width in pixels.</param>
/// <param name="FinalHeight">Output height in pixels.</param>
/// <param name="OriginalBytes">Source size in bytes.</param>
/// <param name="FinalBytes">Output size in bytes.</param>
/// <param name="JpegQuality">Applied JPEG quality (1..100) when compressed, or <c>null</c> when unmodified.</param>
/// <param name="EstimatedOriginalTokens">Estimated source vision tokens.</param>
/// <param name="EstimatedFinalTokens">Estimated output vision tokens.</param>
/// <param name="AllocatedTokenBudget">Allocated per-image token budget.</param>
/// <param name="Reason">Machine-readable outcome code (<c>ModeDisabled</c>, <c>AlreadyWithinBudget</c>, <c>CompressedToBudget</c>, or <c>CompressedToMinimumBounds</c>).</param>
public sealed record ImageContextCompressionResult(
    byte[] Data,
    string MediaType,
    bool WasCompressed,
    int OriginalWidth,
    int OriginalHeight,
    int FinalWidth,
    int FinalHeight,
    long OriginalBytes,
    long FinalBytes,
    int? JpegQuality,
    int EstimatedOriginalTokens,
    int EstimatedFinalTokens,
    int AllocatedTokenBudget,
    string Reason);

/// <summary>
/// Contract for budget-aware multimodal image preparation.
/// </summary>
public interface IImageContextCompressor
{
    /// <summary>
    /// Evaluates and optionally compresses a multimodal image according to <see cref="ImageContextCompressionRequest.Options"/>.
    /// Never mutates or re-encodes when <see cref="ImageCompressionMode.None"/> is active or the image already fits all limits.
    /// </summary>
    /// <param name="request">Image payload, context window ceiling, turn image count, optional VRAM headroom, and compression policy.</param>
    /// <returns>A transparent <see cref="ImageContextCompressionResult"/> describing the exact transformation.</returns>
    ImageContextCompressionResult Compress(ImageContextCompressionRequest request);
}