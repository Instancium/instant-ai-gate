namespace InstantAIGate.Client.Tests.Imaging;

using System;
using System.Threading.Tasks;
using InstantAIGate.Client.Imaging;
using InstantAIGate.Client.Imaging.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Xunit;

public sealed class SkiaImageContextCompressorTests
{
    [Fact]
    public void ModeNone_ReturnsByteForByteOriginalWithoutMutation()
    {
        byte[] originalPng = CreateSyntheticPng(1600, 1200, seed: 42);
        IImageContextCompressor compressor = new SkiaImageContextCompressor();
        var options = new ImageContextCompressionOptions { Mode = ImageCompressionMode.None };

        ImageContextCompressionResult result = compressor.Compress(new ImageContextCompressionRequest(
            ImageBytes: originalPng,
            MediaType: "image/png",
            ContextWindowTokens: 2048,
            ImageCountInTurn: 1,
            Options: options));

        Assert.False(result.WasCompressed);
        Assert.Same(originalPng, result.Data);
        Assert.Equal(originalPng, result.Data);
        Assert.Equal("image/png", result.MediaType);
        Assert.Null(result.JpegQuality);
        Assert.Equal(1600, result.OriginalWidth);
        Assert.Equal(1200, result.OriginalHeight);
        Assert.Equal(1600, result.FinalWidth);
        Assert.Equal(1200, result.FinalHeight);
        Assert.Equal(originalPng.Length, result.OriginalBytes);
        Assert.Equal(originalPng.Length, result.FinalBytes);
        Assert.Equal("ModeDisabled", result.Reason);
    }

    [Fact]
    public void FitToContextBudget_SmallImageAlreadyWithinLimits_SkipsReencoding()
    {
        byte[] smallPng = CreateSyntheticPng(280, 224, seed: 7);
        IImageContextCompressor compressor = new SkiaImageContextCompressor();
        ImageContextCompressionOptions options = ImageContextCompressionOptions.FromPreset(ImageCompressionPreset.Balanced);

        ImageContextCompressionResult result = compressor.Compress(new ImageContextCompressionRequest(
            ImageBytes: smallPng,
            MediaType: "image/png",
            ContextWindowTokens: 8192,
            ImageCountInTurn: 1,
            Options: options));

        Assert.False(result.WasCompressed);
        Assert.Same(smallPng, result.Data);
        Assert.Equal("image/png", result.MediaType);
        Assert.Null(result.JpegQuality);
        Assert.Equal("AlreadyWithinBudget", result.Reason);
        Assert.True(result.EstimatedFinalTokens <= result.AllocatedTokenBudget);
    }

    [Theory]
    [InlineData(2048)]
    [InlineData(4096)]
    [InlineData(8192)]
    public void FitToContextBudget_ScalesLargeImageUnder2K4K8KContextBudgets(int contextWindow)
    {
        byte[] largePng = CreateSyntheticPng(2400, 1600, seed: 101);
        IImageContextCompressor compressor = new SkiaImageContextCompressor();
        ImageContextCompressionOptions options = ImageContextCompressionOptions.FromPreset(ImageCompressionPreset.Balanced);

        ImageContextCompressionResult result = compressor.Compress(new ImageContextCompressionRequest(
            ImageBytes: largePng,
            MediaType: "image/png",
            ContextWindowTokens: contextWindow,
            ImageCountInTurn: 1,
            Options: options));

        Assert.True(result.WasCompressed);
        Assert.Equal("image/jpeg", result.MediaType);
        Assert.NotNull(result.JpegQuality);
        Assert.InRange(result.JpegQuality.Value, options.MinJpegQuality, options.InitialJpegQuality);
        Assert.True(result.EstimatedFinalTokens <= result.AllocatedTokenBudget);
        Assert.True(result.FinalBytes <= options.MaxPayloadBytes);
        Assert.True(Math.Max(result.FinalWidth, result.FinalHeight) <= options.MaxDimensionPx);
        Assert.Equal(2400, result.OriginalWidth);
        Assert.Equal(1600, result.OriginalHeight);
        Assert.True(result.FinalBytes < result.OriginalBytes);

        using SKBitmap? decoded = SKBitmap.Decode(result.Data);
        Assert.NotNull(decoded);
        Assert.Equal(result.FinalWidth, decoded.Width);
        Assert.Equal(result.FinalHeight, decoded.Height);
    }

    [Fact]
    public void CompressionPresets_ProduceDistinctBudgetsAndSizes()
    {
        byte[] largePng = CreateSyntheticPng(2200, 1650, seed: 33);
        IImageContextCompressor compressor = new SkiaImageContextCompressor();

        ImageContextCompressionResult original = compressor.Compress(new ImageContextCompressionRequest(
            largePng, "image/png", 4096, 1, ImageContextCompressionOptions.FromPreset(ImageCompressionPreset.Original)));
        ImageContextCompressionResult high = compressor.Compress(new ImageContextCompressionRequest(
            largePng, "image/png", 4096, 1, ImageContextCompressionOptions.FromPreset(ImageCompressionPreset.High)));
        ImageContextCompressionResult balanced = compressor.Compress(new ImageContextCompressionRequest(
            largePng, "image/png", 4096, 1, ImageContextCompressionOptions.FromPreset(ImageCompressionPreset.Balanced)));
        ImageContextCompressionResult compact = compressor.Compress(new ImageContextCompressionRequest(
            largePng, "image/png", 4096, 1, ImageContextCompressionOptions.FromPreset(ImageCompressionPreset.Compact)));

        Assert.False(original.WasCompressed);
        Assert.True(high.WasCompressed);
        Assert.True(balanced.WasCompressed);
        Assert.True(compact.WasCompressed);
        Assert.True(compact.AllocatedTokenBudget < balanced.AllocatedTokenBudget);
        Assert.True(balanced.AllocatedTokenBudget < high.AllocatedTokenBudget);
        Assert.True(compact.EstimatedFinalTokens <= balanced.EstimatedFinalTokens);
        Assert.True(balanced.EstimatedFinalTokens <= high.EstimatedFinalTokens);
        Assert.True(compact.FinalBytes < high.FinalBytes);
    }

    [Fact]
    public void MultipleImagesInTurn_DividesTokenBudgetEvenlyAcrossAttachments()
    {
        byte[] largePng = CreateSyntheticPng(2000, 1500, seed: 55);
        IImageContextCompressor compressor = new SkiaImageContextCompressor();
        ImageContextCompressionOptions options = ImageContextCompressionOptions.FromPreset(ImageCompressionPreset.Balanced);

        ImageContextCompressionResult singleImage = compressor.Compress(
            new ImageContextCompressionRequest(largePng, "image/png", 4096, ImageCountInTurn: 1, options));
        ImageContextCompressionResult fourImages = compressor.Compress(
            new ImageContextCompressionRequest(largePng, "image/png", 4096, ImageCountInTurn: 4, options));

        Assert.True(fourImages.AllocatedTokenBudget < singleImage.AllocatedTokenBudget);
        Assert.True(fourImages.EstimatedFinalTokens <= fourImages.AllocatedTokenBudget);
        Assert.True(fourImages.FinalWidth < singleImage.FinalWidth);
        Assert.True(fourImages.FinalHeight < singleImage.FinalHeight);
    }

    [Theory]
    [InlineData(2000, 1000)]
    [InlineData(900, 1800)]
    public void FitToContextBudget_PreservesAspectRatioWithinRoundingTolerance(int width, int height)
    {
        byte[] sourcePng = CreateSyntheticPng(width, height, seed: 19);
        IImageContextCompressor compressor = new SkiaImageContextCompressor();
        ImageContextCompressionOptions options = ImageContextCompressionOptions.FromPreset(ImageCompressionPreset.Compact);

        ImageContextCompressionResult result = compressor.Compress(
            new ImageContextCompressionRequest(sourcePng, "image/png", 2048, ImageCountInTurn: 1, options));

        Assert.True(result.WasCompressed);
        double originalRatio = (double)width / height;
        double finalRatio = (double)result.FinalWidth / result.FinalHeight;
        Assert.InRange(Math.Abs(originalRatio - finalRatio) / originalRatio, 0.0, 0.03);
    }

    [Fact]
    public void TightPayloadBudget_StepsDownQualityAndDimensionsUntilPayloadFits()
    {
        byte[] noisyPng = CreateSyntheticPng(1400, 1050, seed: 88);
        IImageContextCompressor compressor = new SkiaImageContextCompressor();
        var options = new ImageContextCompressionOptions
        {
            Mode = ImageCompressionMode.FitToContextBudget,
            MaxContextFraction = 0.50,
            InitialJpegQuality = 90,
            MinJpegQuality = 50,
            QualityStep = 10,
            MaxPayloadBytes = 40_000,
            MinDimensionPx = 224
        };

        ImageContextCompressionResult result = compressor.Compress(
            new ImageContextCompressionRequest(noisyPng, "image/png", 8192, ImageCountInTurn: 1, options));

        Assert.True(result.WasCompressed);
        Assert.Equal("image/jpeg", result.MediaType);
        Assert.True(result.FinalBytes <= options.MaxPayloadBytes);
        Assert.NotNull(result.JpegQuality);
        Assert.InRange(result.JpegQuality.Value, options.MinJpegQuality, options.InitialJpegQuality);
    }

    [Fact]
    public void RepeatedCompressions_DisposeSkiaResourcesCleanlyWithoutFaults()
    {
        byte[] sourcePng = CreateSyntheticPng(1200, 900, seed: 123);
        IImageContextCompressor compressor = new SkiaImageContextCompressor();
        ImageContextCompressionOptions options = ImageContextCompressionOptions.FromPreset(ImageCompressionPreset.Balanced);

        for (int i = 0; i < 25; i++)
        {
            ImageContextCompressionResult result = compressor.Compress(
                new ImageContextCompressionRequest(sourcePng, "image/png", 2048, ImageCountInTurn: 2, options));

            Assert.True(result.WasCompressed);
            Assert.True(result.FinalBytes > 0);
            Assert.True(result.EstimatedFinalTokens <= result.AllocatedTokenBudget);
        }
    }

    [Fact]
    public async Task AddInstantAIGateImaging_RegistersSkiaImageContextCompressor()
    {
        var services = new ServiceCollection();
        services.AddInstantAIGateImaging();

        await using ServiceProvider provider = services.BuildServiceProvider(validateScopes: true);
        IImageContextCompressor compressor = provider.GetRequiredService<IImageContextCompressor>();
        Assert.IsType<SkiaImageContextCompressor>(compressor);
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