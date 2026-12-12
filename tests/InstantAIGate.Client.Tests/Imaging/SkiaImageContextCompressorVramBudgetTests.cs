namespace InstantAIGate.Client.Tests.Imaging;

using System;
using InstantAIGate.Client.Imaging;
using SkiaSharp;
using Xunit;

/// <summary>
/// Unit tests verifying absolute per-image token caps on large context windows (16K/32K),
/// VRAM-aware budget throttling when gateway headroom telemetry is supplied, and strict
/// Zero-Mutation pass-through in <see cref="ImageCompressionMode.None"/> mode.
/// </summary>
public sealed class SkiaImageContextCompressorVramBudgetTests
{
    private const long BytesPerMegabyte = 1024L * 1024L;

    [Theory]
    [InlineData(16384)]
    [InlineData(32768)]
    public void Presets_ApplyAbsolutePerImageTokenCapOnLargeContextWindows(int contextWindow)
    {
        var compact = ImageContextCompressionOptions.FromPreset(ImageCompressionPreset.Compact);
        var balanced = ImageContextCompressionOptions.FromPreset(ImageCompressionPreset.Balanced);
        var high = ImageContextCompressionOptions.FromPreset(ImageCompressionPreset.High);

        int compactBudget = SkiaImageContextCompressor.ComputePerImageTokenBudget(contextWindow, 1, compact);
        int balancedBudget = SkiaImageContextCompressor.ComputePerImageTokenBudget(contextWindow, 1, balanced);
        int highBudget = SkiaImageContextCompressor.ComputePerImageTokenBudget(contextWindow, 1, high);

        Assert.Equal(1024, compactBudget);
        Assert.Equal(1536, balancedBudget);
        Assert.Equal(2304, highBudget);
    }

    [Fact]
    public void FitToContextBudget_ThrottlesImageWhenAvailableVramIsLow()
    {
        byte[] sourcePng = CreateSyntheticPng(1600, 1200, seed: 73);
        var compressor = new SkiaImageContextCompressor();
        ImageContextCompressionOptions options = ImageContextCompressionOptions.FromPreset(ImageCompressionPreset.Balanced);

        ImageContextCompressionResult unconstrained = compressor.Compress(new ImageContextCompressionRequest(
            ImageBytes: sourcePng,
            MediaType: "image/png",
            ContextWindowTokens: 16384,
            ImageCountInTurn: 1,
            Options: options,
            AvailableVramBytes: null));

        // 512 MB free VRAM with 384 MB reserve leaves 128 MB -> ~500 vision tokens at 256 MB / 1000 tokens.
        ImageContextCompressionResult vramConstrained = compressor.Compress(new ImageContextCompressionRequest(
            ImageBytes: sourcePng,
            MediaType: "image/png",
            ContextWindowTokens: 16384,
            ImageCountInTurn: 1,
            Options: options,
            AvailableVramBytes: 512L * BytesPerMegabyte));

        Assert.True(unconstrained.WasCompressed);
        Assert.True(vramConstrained.WasCompressed);
        Assert.True(vramConstrained.AllocatedTokenBudget < unconstrained.AllocatedTokenBudget);
        Assert.True(vramConstrained.EstimatedFinalTokens <= vramConstrained.AllocatedTokenBudget);
        Assert.True(vramConstrained.FinalWidth < unconstrained.FinalWidth);
        Assert.True(vramConstrained.FinalHeight < unconstrained.FinalHeight);
    }

    [Fact]
    public void ModeNone_RemainsStrictlyZeroMutationEvenUnderCriticalVramPressure()
    {
        byte[] originalPng = CreateSyntheticPng(1600, 1200, seed: 91);
        var compressor = new SkiaImageContextCompressor();
        ImageContextCompressionOptions options = ImageContextCompressionOptions.FromPreset(ImageCompressionPreset.Original);

        ImageContextCompressionResult result = compressor.Compress(new ImageContextCompressionRequest(
            ImageBytes: originalPng,
            MediaType: "image/png",
            ContextWindowTokens: 16384,
            ImageCountInTurn: 1,
            Options: options,
            AvailableVramBytes: 128L * BytesPerMegabyte));

        Assert.False(result.WasCompressed);
        Assert.Same(originalPng, result.Data);
        Assert.Equal("image/png", result.MediaType);
        Assert.Equal("ModeDisabled", result.Reason);
    }

    [Fact]
    public void Compress_NegativeAvailableVramBytes_ThrowsArgumentOutOfRangeException()
    {
        byte[] png = CreateSyntheticPng(256, 256, seed: 5);
        var compressor = new SkiaImageContextCompressor();
        ImageContextCompressionOptions options = ImageContextCompressionOptions.FromPreset(ImageCompressionPreset.Balanced);

        Assert.Throws<ArgumentOutOfRangeException>(() => compressor.Compress(new ImageContextCompressionRequest(
            ImageBytes: png,
            MediaType: "image/png",
            ContextWindowTokens: 8192,
            ImageCountInTurn: 1,
            Options: options,
            AvailableVramBytes: -1)));
    }

    private static byte[] CreateSyntheticPng(int width, int height, int seed)
    {
        var random = new Random(seed);
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        Span<byte> pixels = bitmap.GetPixelSpan();
        int offset = 0;
        for (int y = 0; y < height; y++)
        {
            int baseG = (y * 255) / Math.Max(1, height - 1);
            for (int x = 0; x < width; x++)
            {
                int baseR = (x * 255) / Math.Max(1, width - 1);
                int noise = random.Next(-28, 29);
                pixels[offset++] = (byte)Math.Clamp(baseR + noise, 0, 255);
                pixels[offset++] = (byte)Math.Clamp(baseG - noise, 0, 255);
                pixels[offset++] = (byte)Math.Clamp(((baseR + baseG) / 2) + (noise / 2), 0, 255);
                pixels[offset++] = 255;
            }
        }

        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }
}