using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace Cercano.Desktop;

public static class ImageDecoder
{
    private const int MaxEncodedBytes = 32 * 1024 * 1024;
    private const int MaxPixels = 16_000_000;
    private const int MaxSide = 16_384;
    private const int ThumbnailSide = 192;
    private const string InvalidImageMessage = "The image is invalid or exceeds the allowed limits.";
    private static readonly SemaphoreSlim DecodeSlot = new(1, 1);

    /// <summary>
    /// Decodes a still image (the first frame for animated inputs). The caller owns the
    /// returned bitmap and must not modify <paramref name="data"/> until the task completes.
    /// </summary>
    public static async Task<Bitmap> DecodeAsync(byte[] data, string mediaType, bool thumbnail, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (data is null || data.Length == 0 || data.Length > MaxEncodedBytes)
            throw InvalidImage();

        var format = mediaType?.ToLowerInvariant() switch
        {
            "image/png" => SKEncodedImageFormat.Png,
            "image/jpeg" => SKEncodedImageFormat.Jpeg,
            "image/webp" => SKEncodedImageFormat.Webp,
            "image/gif" => SKEncodedImageFormat.Gif,
            _ => throw InvalidImage()
        };

        await DecodeSlot.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Decode(data, format, thumbnail, token), token).ConfigureAwait(false);
        }
        finally
        {
            DecodeSlot.Release();
        }
    }

    private static Bitmap Decode(byte[] data, SKEncodedImageFormat format, bool thumbnail, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = new MemoryStream(data, writable: false);
        using var codec = SKCodec.Create(stream);
        if (codec is null || codec.EncodedFormat != format)
            throw InvalidImage();

        var source = codec.Info;
        if (source.Width <= 0 || source.Height <= 0 || source.Width > MaxSide || source.Height > MaxSide ||
            (long)source.Width * source.Height > MaxPixels)
            throw InvalidImage();

        token.ThrowIfCancellationRequested();
        var opaque = source.AlphaType == SKAlphaType.Opaque;
        var alpha = opaque ? SKAlphaType.Opaque : SKAlphaType.Premul;
        var info = new SKImageInfo(source.Width, source.Height, SKColorType.Bgra8888, alpha);
        using var decoded = new SKBitmap();
        if (!decoded.TryAllocPixels(info) ||
            codec.GetPixels(info, decoded.GetPixels(), decoded.RowBytes, new SKCodecOptions(0)) != SKCodecResult.Success)
            throw InvalidImage();

        token.ThrowIfCancellationRequested();
        var longest = Math.Max(info.Width, info.Height);
        if (!thumbnail || longest <= ThumbnailSide)
            return CopyToAvalonia(decoded, opaque, token);

        var width = Math.Max(1, info.Width * ThumbnailSide / longest);
        var height = Math.Max(1, info.Height * ThumbnailSide / longest);
        using var resized = new SKBitmap();
        if (!resized.TryAllocPixels(new SKImageInfo(width, height, info.ColorType, alpha)) ||
            !decoded.ScalePixels(resized, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None)))
            throw InvalidImage();

        return CopyToAvalonia(resized, opaque, token);
    }

    private static Bitmap CopyToAvalonia(SKBitmap pixels, bool opaque, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var bitmap = new Bitmap(PixelFormat.Bgra8888, opaque ? AlphaFormat.Opaque : AlphaFormat.Premul,
            pixels.GetPixels(), new(pixels.Width, pixels.Height), new(96, 96), pixels.RowBytes);
        if (token.IsCancellationRequested)
        {
            bitmap.Dispose();
            token.ThrowIfCancellationRequested();
        }
        return bitmap;
    }

    private static InvalidDataException InvalidImage() => new(InvalidImageMessage);
}
