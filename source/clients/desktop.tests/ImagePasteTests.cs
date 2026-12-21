using System.Runtime.InteropServices;
using Avalonia.Skia;
using SkiaSharp;
using Xunit;

namespace Cercano.Desktop.Tests;

[Collection("Image decoder")]
public sealed class ImagePasteTests : IDisposable
{
    private const int MiB = 1 << 20;
    private readonly string directory = Path.Combine(AppContext.BaseDirectory, $"image-paste-tests-{Guid.NewGuid():N}");

    static ImagePasteTests() => SkiaPlatform.Initialize();

    public ImagePasteTests() => Directory.CreateDirectory(directory);

    [Fact]
    public async Task ReadsQuotedAndEscapedPathsInOrderAndUsesContentNotExtensions()
    {
        var png = Encode(SKEncodedImageFormat.Png);
        var jpeg = Encode(SKEncodedImageFormat.Jpeg);
        var webp = Encode(SKEncodedImageFormat.Webp);
        var first = Write("first picture.txt", png);
        var second = Write("second picture.png", jpeg);
        var third = Write("third picture", webp);
        var input = $" \t'{first}'\r\n{Quote(second)}\t{Escape(third)}  ";

        var blocks = await ImagePaste.ReadAsync(input, default);

        Assert.Collection(blocks,
            b => AssertBlock(b, "image/png", png),
            b => AssertBlock(b, "image/jpeg", jpeg),
            b => AssertBlock(b, "image/webp", webp));
    }

    [Fact]
    public async Task ReadsDirectPathsWithSpacesAndApostrophesInOrder()
    {
        var png = Encode(SKEncodedImageFormat.Png);
        var jpeg = Encode(SKEncodedImageFormat.Jpeg);
        var first = Write("first picture.png", png);
        var second = Write("second picture's copy.jpg", jpeg);

        var blocks = await ImagePaste.ReadFilesAsync([first, second], default);

        Assert.Collection(blocks,
            b => AssertBlock(b, "image/png", png),
            b => AssertBlock(b, "image/jpeg", jpeg));
    }

    [Fact]
    public async Task DirectPathsReturnNoBlocksIfAnyPathFails()
    {
        var png = Encode(SKEncodedImageFormat.Png);
        var picture = Write("picture.png", png);
        var plainText = Write("not-a-picture.png", "plain text"u8.ToArray());
        var corrupt = Write("header-only.png", png[..8]);
        var missing = Path.Combine(directory, "missing.png");

        foreach (var other in new[] { plainText, corrupt, missing, directory, "https://example.invalid/a.png" })
            Assert.Empty(await ImagePaste.ReadFilesAsync([picture, other], default));
    }

    [Fact]
    public async Task DirectPathsAcceptSixteenButRejectSeventeen()
    {
        var picture = Write("picture.png", Encode(SKEncodedImageFormat.Png));
        var paths = Enumerable.Repeat(picture, 17).ToArray();

        Assert.Equal(16, (await ImagePaste.ReadFilesAsync(paths[..16], default)).Count);
        Assert.Empty(await ImagePaste.ReadFilesAsync(paths, default));
    }

    [Fact]
    public async Task ReadsGif()
    {
        var gif = Convert.FromBase64String("R0lGODlhAQABAIAAAP8AAAAA/yH5BAAKAAAALAAAAAABAAEAAAICRAEAIfkEAAoAAAAsAAAAAAEAAQAAAgJMAQA7");
        var block = Assert.Single(await ImagePaste.ReadAsync(Quote(Write("animation", gif)), default));
        AssertBlock(block, "image/gif", gif);
    }

    [Fact]
    public async Task ReturnsNoBlocksForMixedCorruptOrMissingPaths()
    {
        var png = Encode(SKEncodedImageFormat.Png);
        var picture = Quote(Write("picture.png", png));
        var plainText = Quote(Write("not-a-picture.png", "plain text"u8.ToArray()));
        var corrupt = Quote(Write("header-only.png", png[..8]));
        var missing = Quote(Path.Combine(directory, "missing.png"));

        foreach (var other in new[] { plainText, corrupt, missing, Quote(directory), "literal words" })
            Assert.Empty(await ImagePaste.ReadAsync($"{picture}\n{other}", default));

        Assert.Empty(await ImagePaste.ReadAsync($"{picture[..^1]}", default));
        Assert.Empty(await ImagePaste.ReadAsync(" \t\r\n", default));
    }

    [Theory]
    [InlineData("https://example.invalid/a.png")]
    [InlineData("file://localhost/a.png")]
    [InlineData(@"\\localhost\image-paste-test\a.png")]
    [InlineData(@"'\\localhost\image-paste-test\a.png'")]
    [InlineData("//localhost/image-paste-test/a.png")]
    [InlineData(@"\\.\NUL")]
    public async Task RejectsUriAndNetworkOrDevicePathSyntax(string input) =>
        Assert.Empty(await ImagePaste.ReadAsync(input, default));

    [Fact]
    public async Task RejectsFifoWithoutWaitingForAWriter()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
            return;
        var fifo = Path.Combine(directory, "named-pipe.png");
        Assert.Equal(0, MakeFifo(fifo, 0x180)); // 0600

        Assert.Empty(await ImagePaste.ReadAsync(Quote(fifo), default).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task EnforcesPerFileAndAggregateByteLimits()
    {
        var png = Encode(SKEncodedImageFormat.Png);
        var sixteen = Quote(Write("sixteen.png", png, 16 * MiB));
        var twenty = Quote(Write("twenty.png", png, 20 * MiB));
        var tooBig = Quote(Write("too-big.png", png, 20 * MiB + 1));

        Assert.Equal(20 * MiB, Assert.Single(await ImagePaste.ReadAsync(twenty, default)).Data!.Length);
        Assert.Empty(await ImagePaste.ReadAsync(tooBig, default));
        Assert.Equal(2, (await ImagePaste.ReadAsync($"{sixteen}\n{sixteen}", default)).Count);
        Assert.Empty(await ImagePaste.ReadAsync($"{sixteen}\n{twenty}", default));
    }

    [Fact]
    public async Task AcceptsSixteenPathsButNotSeventeen()
    {
        var picture = Quote(Write("picture.png", Encode(SKEncodedImageFormat.Png)));
        var sixteen = string.Join("\n", Enumerable.Repeat(picture, 16));
        Assert.Equal(16, (await ImagePaste.ReadAsync(sixteen, default)).Count);
        Assert.Empty(await ImagePaste.ReadAsync($"{sixteen}\n{picture}", default));
    }

    [Fact]
    public async Task HonorsPreCanceledToken()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ImagePaste.ReadAsync("literal paste", new CancellationToken(canceled: true)));
    }

    private static void AssertBlock(SavedBlock block, string mediaType, byte[] data)
    {
        Assert.Empty(block.Text);
        Assert.Equal(mediaType, block.MediaType);
        Assert.Equal(data, block.Data);
    }

    private string Write(string name, byte[] bytes, int? length = null)
    {
        var path = Path.Combine(directory, name);
        using var stream = File.Create(path);
        stream.Write(bytes);
        if (length.HasValue)
            stream.SetLength(length.Value);
        return path;
    }

    private static byte[] Encode(SKEncodedImageFormat format)
    {
        using var pixels = new SKBitmap(2, 2, SKColorType.Bgra8888, SKAlphaType.Opaque);
        pixels.Erase(SKColors.Red);
        using var encoded = pixels.Encode(format, 90);
        return encoded.ToArray();
    }

    private static string Quote(string path) => $"\"{path}\"";

    private static string Escape(string path) =>
        (OperatingSystem.IsWindows() ? path : path.Replace("\\", "\\\\"))
        .Replace(" ", "\\ ").Replace("'", "\\'").Replace("\"", "\\\"");

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakeFifo(string path, uint mode);

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
