using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Skia;
using SkiaSharp;
using Xunit;

namespace Cercano.Desktop.Tests;

// SkiaPlatform.Initialize registers Avalonia's renderer globally.
[CollectionDefinition("Image decoder", DisableParallelization = true)]
public sealed class ImageDecoderCollection;

[Collection("Image decoder")]
public sealed class ImageDecoderTests
{
    private const string ErrorMessage = "The image is invalid or exceeds the allowed limits.";

    static ImageDecoderTests() => SkiaPlatform.Initialize();

    [Theory]
    [InlineData(SKEncodedImageFormat.Png, "image/png")]
    [InlineData(SKEncodedImageFormat.Jpeg, "image/jpeg")]
    [InlineData(SKEncodedImageFormat.Webp, "image/webp")]
    public async Task DecodesPixelsWithTheDeclaredFormat(SKEncodedImageFormat format, string mediaType)
    {
        using var bitmap = await ImageDecoder.DecodeAsync(Encode(24, 12, format), mediaType, false, default);
        Assert.Equal(new PixelSize(24, 12), bitmap.PixelSize);
        var pixel = ReadPixel(bitmap);
        Assert.InRange((int)pixel.Red, 240, 255);
        Assert.InRange((int)pixel.Green, 0, 16);
        Assert.InRange((int)pixel.Blue, 0, 16);
        Assert.Equal(255, pixel.Alpha);
    }

    [Fact]
    public async Task PreservesTransparency()
    {
        using var pixels = new SKBitmap(1, 1, SKColorType.Bgra8888, SKAlphaType.Premul);
        pixels.Erase(new SKColor(255, 0, 0, 128));
        using var encoded = pixels.Encode(SKEncodedImageFormat.Png, 100);
        using var bitmap = await ImageDecoder.DecodeAsync(encoded.ToArray(), "image/png", false, default);
        Assert.Equal(new SKColor(255, 0, 0, 128), ReadPixel(bitmap));
    }

    [Fact]
    public async Task AnimatedGifReturnsTheFirstFrame()
    {
        // A red frame followed by a blue frame, both 1x1.
        var data = Convert.FromBase64String("R0lGODlhAQABAIAAAP8AAAAA/yH5BAAKAAAALAAAAAABAAEAAAICRAEAIfkEAAoAAAAsAAAAAAEAAQAAAgJMAQA7");
        using var bitmap = await ImageDecoder.DecodeAsync(data, "image/gif", false, default);
        Assert.Equal(new PixelSize(1, 1), bitmap.PixelSize);
        Assert.Equal(SKColors.Red, ReadPixel(bitmap));
    }

    [Theory]
    [InlineData(400, 200, 192, 96)]
    [InlineData(200, 400, 96, 192)]
    [InlineData(400, 1, 192, 1)]
    [InlineData(24, 12, 24, 12)]
    public async Task ThumbnailFitsWithoutUpscaling(int width, int height, int expectedWidth, int expectedHeight)
    {
        using var bitmap = await ImageDecoder.DecodeAsync(Encode(width, height), "image/png", true, default);
        Assert.Equal(new PixelSize(expectedWidth, expectedHeight), bitmap.PixelSize);
        Assert.Equal(SKColors.Red, ReadPixel(bitmap));
    }

    [Theory]
    [InlineData(2048, 1240, 480, 290)]
    [InlineData(400, 1600, 75, 300)]
    [InlineData(480, 300, 480, 300)]
    [InlineData(24, 12, 24, 12)]
    public async Task DecodeWithinFitsBothSidesWithoutUpscaling(int width, int height, int expectedWidth, int expectedHeight)
    {
        using var bitmap = await ImageDecoder.DecodeWithinAsync(Encode(width, height), "image/png", new(480, 300), default);
        Assert.Equal(new PixelSize(expectedWidth, expectedHeight), bitmap.PixelSize);
    }

    [Fact]
    public async Task RejectsEmptyMalformedTruncatedMismatchedAndUnsupportedImages()
    {
        var png = Encode(64, 64);
        await AssertInvalid([], "image/png");
        await AssertInvalid([1, 2, 3, 4], "image/png");
        await AssertInvalid(png[..(png.Length / 2)], "image/png");
        await AssertInvalid(png, "image/jpeg");
        await AssertInvalid(png, "image/svg+xml");
    }

    [Fact]
    public async Task RejectsOversizedEncodedInput()
    {
        var oversized = new byte[32 * 1024 * 1024 + 1];
        Encode(1, 1).CopyTo(oversized, 0);
        await AssertInvalid(oversized, "image/png");
    }

    [Theory]
    [InlineData(16_385, 1)]
    [InlineData(1, 16_385)]
    [InlineData(4_001, 4_000)]
    public async Task RejectsOversizedDimensionsEvenForThumbnails(int width, int height)
    {
        await AssertInvalid(Encode(width, height), "image/png", thumbnail: true);
    }

    [Fact]
    public async Task AcceptsTheMaximumSide()
    {
        using var bitmap = await ImageDecoder.DecodeAsync(Encode(16_384, 1), "image/png", false, default);
        Assert.Equal(new PixelSize(16_384, 1), bitmap.PixelSize);
    }

    [Fact]
    public async Task HonorsPreCanceledToken()
    {
        var token = new CancellationToken(canceled: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ImageDecoder.DecodeAsync(Encode(1, 1), "image/png", false, token));
    }

    private static async Task AssertInvalid(byte[] data, string mediaType, bool thumbnail = false)
    {
        var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ImageDecoder.DecodeAsync(data, mediaType, thumbnail, default));
        Assert.Equal(ErrorMessage, exception.Message);
    }

    private static byte[] Encode(int width, int height, SKEncodedImageFormat format = SKEncodedImageFormat.Png)
    {
        using var pixels = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        pixels.Erase(SKColors.Red);
        using var encoded = pixels.Encode(format, 100);
        return encoded.ToArray();
    }

    private static SKColor ReadPixel(Bitmap bitmap)
    {
        using var stream = new MemoryStream();
        bitmap.Save(stream, new PngBitmapEncoderOptions());
        stream.Position = 0;
        using var pixels = SKBitmap.Decode(stream);
        return pixels.GetPixel(0, 0);
    }
}
