namespace InstantAIGate.Client.Imaging;

using System;
using SkiaSharp;

/// <summary>
/// SkiaSharp-backed <see cref="IImageContextCompressor"/> fitting raster images into a model's
/// context token budget, optional live GPU VRAM headroom, and transport payload ceiling while
/// preserving aspect ratio and zero-mutation semantics.
/// </summary>
public sealed class SkiaImageContextCompressor : IImageContextCompressor
{
    private const string JpegMediaType = "image/jpeg";
    private const int MaxDownscaleIterations = 8;
    private const double SecondaryDownscaleFactor = 0.80;
    private const double BytesPerMegabyte = 1024.0 * 1024.0;

    /// <summary>
    /// High-quality linear mipmap sampling avoids aliasing artifacts during proportional downscaling
    /// without invoking obsolete <c>SKFilterQuality</c> APIs.
    /// </summary>
    private static readonly SKSamplingOptions DownscaleSampling =
        new(SKFilterMode.Linear, SKMipmapMode.Linear);

    /// <inheritdoc />
    public ImageContextCompressionResult Compress(ImageContextCompressionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.ImageBytes);
        ArgumentNullException.ThrowIfNull(request.Options);
        if (request.ImageBytes.Length == 0)
        {
            throw new ArgumentException("Image payload must not be empty.", nameof(request));
        }

        if (request.ContextWindowTokens < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                request.ContextWindowTokens,
                "ContextWindowTokens must be positive.");
        }

        if (request.ImageCountInTurn < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                request.ImageCountInTurn,
                "ImageCountInTurn must be at least 1.");
        }

        if (request.AvailableVramBytes is < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                request.AvailableVramBytes,
                "AvailableVramBytes must not be negative.");
        }

        ImageContextCompressionOptions options = request.Options;
        options.Validate();
        string mediaType = string.IsNullOrWhiteSpace(request.MediaType)
            ? "application/octet-stream"
            : request.MediaType.Trim();

        int allocatedBudget = ComputePerImageTokenBudget(
            request.ContextWindowTokens,
            request.ImageCountInTurn,
            options,
            request.AvailableVramBytes);

        if (options.Mode == ImageCompressionMode.None)
        {
            (int headerW, int headerH) = TryReadHeaderDimensions(request.ImageBytes);
            int estimated = headerW > 0 && headerH > 0
                ? EstimateVisionTokens(headerW, headerH, options.PatchSize)
                : 0;
            return new ImageContextCompressionResult(
                Data: request.ImageBytes,
                MediaType: mediaType,
                WasCompressed: false,
                OriginalWidth: headerW,
                OriginalHeight: headerH,
                FinalWidth: headerW,
                FinalHeight: headerH,
                OriginalBytes: request.ImageBytes.Length,
                FinalBytes: request.ImageBytes.Length,
                JpegQuality: null,
                EstimatedOriginalTokens: estimated,
                EstimatedFinalTokens: estimated,
                AllocatedTokenBudget: allocatedBudget,
                Reason: "ModeDisabled");
        }

        using SKBitmap? sourceBitmap = SKBitmap.Decode(request.ImageBytes);
        if (sourceBitmap is null || sourceBitmap.Width <= 0 || sourceBitmap.Height <= 0)
        {
            throw new InvalidOperationException("Unable to decode raster image payload with SkiaSharp.");
        }

        int origWidth = sourceBitmap.Width;
        int origHeight = sourceBitmap.Height;
        int origTokens = EstimateVisionTokens(origWidth, origHeight, options.PatchSize);
        bool fitsTokens = origTokens <= allocatedBudget;
        bool fitsDimension = Math.Max(origWidth, origHeight) <= options.MaxDimensionPx;
        bool fitsPayload = request.ImageBytes.Length <= options.MaxPayloadBytes;
        if (fitsTokens && fitsDimension && fitsPayload)
        {
            return new ImageContextCompressionResult(
                Data: request.ImageBytes,
                MediaType: mediaType,
                WasCompressed: false,
                OriginalWidth: origWidth,
                OriginalHeight: origHeight,
                FinalWidth: origWidth,
                FinalHeight: origHeight,
                OriginalBytes: request.ImageBytes.Length,
                FinalBytes: request.ImageBytes.Length,
                JpegQuality: null,
                EstimatedOriginalTokens: origTokens,
                EstimatedFinalTokens: origTokens,
                AllocatedTokenBudget: allocatedBudget,
                Reason: "AlreadyWithinBudget");
        }

        (int targetWidth, int targetHeight) = ComputeInitialTargetDimensions(
            origWidth,
            origHeight,
            allocatedBudget,
            options);

        byte[]? bestBytes = null;
        int bestWidth = targetWidth;
        int bestHeight = targetHeight;
        int bestQuality = options.MinJpegQuality;

        for (int pass = 0; pass < MaxDownscaleIterations; pass++)
        {
            bool needsResize = targetWidth != origWidth || targetHeight != origHeight;
            SKBitmap? resizedBitmap = null;
            try
            {
                SKBitmap workingBitmap = sourceBitmap;
                if (needsResize)
                {
                    var targetInfo = new SKImageInfo(targetWidth, targetHeight, sourceBitmap.ColorType, sourceBitmap.AlphaType);
                    resizedBitmap = sourceBitmap.Resize(targetInfo, DownscaleSampling)
                        ?? throw new InvalidOperationException(
                            $"SkiaSharp failed to resize image from {origWidth}x{origHeight} to {targetWidth}x{targetHeight}.");
                    workingBitmap = resizedBitmap;
                }

                using SKImage image = SKImage.FromBitmap(workingBitmap);
                int quality = options.InitialJpegQuality;
                while (true)
                {
                    using SKData encoded = image.Encode(SKEncodedImageFormat.Jpeg, quality)
                        ?? throw new InvalidOperationException(
                            $"SkiaSharp failed to encode JPEG at quality {quality}.");
                    if (bestBytes is null || encoded.Size < bestBytes.Length)
                    {
                        bestBytes = encoded.ToArray();
                        bestWidth = targetWidth;
                        bestHeight = targetHeight;
                        bestQuality = quality;
                    }

                    if (encoded.Size <= options.MaxPayloadBytes)
                    {
                        byte[] finalData = bestBytes.Length == encoded.Size ? bestBytes : encoded.ToArray();
                        int finalTokens = EstimateVisionTokens(targetWidth, targetHeight, options.PatchSize);
                        return new ImageContextCompressionResult(
                            Data: finalData,
                            MediaType: JpegMediaType,
                            WasCompressed: true,
                            OriginalWidth: origWidth,
                            OriginalHeight: origHeight,
                            FinalWidth: targetWidth,
                            FinalHeight: targetHeight,
                            OriginalBytes: request.ImageBytes.Length,
                            FinalBytes: finalData.Length,
                            JpegQuality: quality,
                            EstimatedOriginalTokens: origTokens,
                            EstimatedFinalTokens: finalTokens,
                            AllocatedTokenBudget: allocatedBudget,
                            Reason: "CompressedToBudget");
                    }

                    if (quality <= options.MinJpegQuality)
                    {
                        break;
                    }

                    quality = Math.Max(options.MinJpegQuality, quality - options.QualityStep);
                }
            }
            finally
            {
                resizedBitmap?.Dispose();
            }

            if (Math.Max(targetWidth, targetHeight) <= options.MinDimensionPx)
            {
                break;
            }

            (int nextW, int nextH) = ShrinkProportionally(
                origWidth,
                origHeight,
                targetWidth,
                targetHeight,
                SecondaryDownscaleFactor,
                options.MinDimensionPx);
            if (nextW == targetWidth && nextH == targetHeight)
            {
                break;
            }

            targetWidth = nextW;
            targetHeight = nextH;
        }

        byte[] fallbackBytes = bestBytes
            ?? throw new InvalidOperationException("Image compression failed to produce an encoded JPEG payload.");
        return new ImageContextCompressionResult(
            Data: fallbackBytes,
            MediaType: JpegMediaType,
            WasCompressed: true,
            OriginalWidth: origWidth,
            OriginalHeight: origHeight,
            FinalWidth: bestWidth,
            FinalHeight: bestHeight,
            OriginalBytes: request.ImageBytes.Length,
            FinalBytes: fallbackBytes.Length,
            JpegQuality: bestQuality,
            EstimatedOriginalTokens: origTokens,
            EstimatedFinalTokens: EstimateVisionTokens(bestWidth, bestHeight, options.PatchSize),
            AllocatedTokenBudget: allocatedBudget,
            Reason: "CompressedToMinimumBounds");
    }

    /// <summary>
    /// Estimates the vision encoder token count for given pixel dimensions and patch size.
    /// </summary>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="patchSize">Encoder patch edge length in pixels.</param>
    /// <returns>Estimated patch token count.</returns>
    public static int EstimateVisionTokens(int width, int height, int patchSize)
    {
        if (width <= 0 || height <= 0 || patchSize <= 0)
        {
            return 0;
        }

        int patchesX = Math.Max(1, (int)Math.Ceiling((double)width / patchSize));
        int patchesY = Math.Max(1, (int)Math.Ceiling((double)height / patchSize));
        return patchesX * patchesY;
    }

    /// <summary>
    /// Computes the per-image token budget by splitting the configured context fraction evenly
    /// across all attachments in the current turn and applying <see cref="ImageContextCompressionOptions.MaxTokenBudgetPerImage"/>.
    /// </summary>
    /// <param name="contextWindowTokens">Active model context window ceiling.</param>
    /// <param name="imageCountInTurn">Number of images attached to the turn.</param>
    /// <param name="options">Validated compression options.</param>
    /// <returns>Per-image token budget.</returns>
    public static int ComputePerImageTokenBudget(
        int contextWindowTokens,
        int imageCountInTurn,
        ImageContextCompressionOptions options) =>
        ComputePerImageTokenBudget(contextWindowTokens, imageCountInTurn, options, availableVramBytes: null);

    /// <summary>
    /// Computes the per-image token budget constrained by the context window fraction, optional
    /// <see cref="ImageContextCompressionOptions.MaxTokenBudgetPerImage"/> ceiling, and optional
    /// live free GPU VRAM headroom.
    /// </summary>
    /// <param name="contextWindowTokens">Active model context window ceiling.</param>
    /// <param name="imageCountInTurn">Number of images attached to the turn.</param>
    /// <param name="options">Validated compression options.</param>
    /// <param name="availableVramBytes">Optional live free GPU VRAM in bytes from gateway telemetry.</param>
    /// <returns>Per-image token budget.</returns>
    public static int ComputePerImageTokenBudget(
        int contextWindowTokens,
        int imageCountInTurn,
        ImageContextCompressionOptions options,
        long? availableVramBytes)
    {
        ArgumentNullException.ThrowIfNull(options);
        int safeCount = Math.Max(1, imageCountInTurn);
        int totalBudget = Math.Max(1, (int)Math.Floor(contextWindowTokens * options.MaxContextFraction));
        int rawPerImage = Math.Max(1, totalBudget / safeCount);
        if (options.MaxTokenBudgetPerImage is int maxCap)
        {
            rawPerImage = Math.Min(rawPerImage, maxCap);
        }

        if (availableVramBytes is long freeVram && options.VisionVramMbPer1000Tokens > 0)
        {
            double freeVramMb = Math.Max(0L, freeVram) / BytesPerMegabyte;
            double usableVramMb = Math.Max(0.0, freeVramMb - options.MinFreeVramMbForVision);
            int totalVramTokens = (int)Math.Floor((usableVramMb / options.VisionVramMbPer1000Tokens) * 1000.0);
            int vramPerImage = Math.Max(1, totalVramTokens / safeCount);
            rawPerImage = Math.Min(rawPerImage, vramPerImage);
        }

        int safeFloor = Math.Min(options.MinTokenBudgetPerImage, Math.Max(1, contextWindowTokens / safeCount));
        if (options.MaxTokenBudgetPerImage is int capFloor)
        {
            safeFloor = Math.Min(safeFloor, capFloor);
        }

        return Math.Max(safeFloor, rawPerImage);
    }

    private static (int Width, int Height) ComputeInitialTargetDimensions(
        int origWidth,
        int origHeight,
        int allocatedBudget,
        ImageContextCompressionOptions options)
    {
        double scale = 1.0;
        int maxSide = Math.Max(origWidth, origHeight);
        if (maxSide > options.MaxDimensionPx)
        {
            scale = Math.Min(scale, (double)options.MaxDimensionPx / maxSide);
        }

        double maxPixelArea = (double)allocatedBudget * options.PatchSize * options.PatchSize;
        double currentArea = (double)origWidth * origHeight;
        if (currentArea > maxPixelArea)
        {
            scale = Math.Min(scale, Math.Sqrt(maxPixelArea / currentArea));
        }

        (int targetW, int targetH) = ScaleKeepingAspect(origWidth, origHeight, scale);

        // Compensate for Ceiling(dimension / PatchSize) rounding so final estimated tokens stay within budget.
        int safetySteps = 0;
        while (EstimateVisionTokens(targetW, targetH, options.PatchSize) > allocatedBudget
            && Math.Max(targetW, targetH) > options.MinDimensionPx
            && safetySteps++ < 16)
        {
            scale *= 0.94;
            (int candidateW, int candidateH) = ScaleKeepingAspect(origWidth, origHeight, scale);
            if (Math.Max(candidateW, candidateH) < options.MinDimensionPx)
            {
                double floorScale = (double)options.MinDimensionPx / Math.Max(origWidth, origHeight);
                (targetW, targetH) = ScaleKeepingAspect(origWidth, origHeight, Math.Min(1.0, floorScale));
                break;
            }

            ClampMinimumDimensions(ref candidateW, ref candidateH);
            targetW = candidateW;
            targetH = candidateH;
        }

        return (targetW, targetH);
    }

    private static void ClampMinimumDimensions(ref int width, ref int height)
    {
        if (width < 1)
        {
            width = 1;
        }

        if (height < 1)
        {
            height = 1;
        }
    }

    private static (int Width, int Height) ShrinkProportionally(
        int origWidth,
        int origHeight,
        int currentWidth,
        int currentHeight,
        double factor,
        int minLongSide)
    {
        int currentLong = Math.Max(currentWidth, currentHeight);
        int targetLong = Math.Max(minLongSide, (int)Math.Floor(currentLong * factor));
        if (targetLong >= currentLong)
        {
            targetLong = Math.Max(minLongSide, currentLong - 1);
        }

        double scale = Math.Min(1.0, (double)targetLong / Math.Max(origWidth, origHeight));
        return ScaleKeepingAspect(origWidth, origHeight, scale);
    }

    private static (int Width, int Height) ScaleKeepingAspect(int origWidth, int origHeight, double scale)
    {
        double clampedScale = Math.Clamp(scale, 0.0001, 1.0);
        int width = Math.Max(1, (int)Math.Round(origWidth * clampedScale, MidpointRounding.AwayFromZero));
        int height = Math.Max(1, (int)Math.Round(origHeight * clampedScale, MidpointRounding.AwayFromZero));
        return (width, height);
    }

    private static (int Width, int Height) TryReadHeaderDimensions(byte[] bytes)
    {
        try
        {
            using var stream = new SKMemoryStream(bytes);
            using SKCodec? codec = SKCodec.Create(stream);
            if (codec is not null)
            {
                SKImageInfo info = codec.Info;
                if (info.Width > 0 && info.Height > 0)
                {
                    return (info.Width, info.Height);
                }
            }
        }
        catch
        {
            // Header inspection in Mode=None is best-effort and must never fail pass-through.
        }

        return (0, 0);
    }
}