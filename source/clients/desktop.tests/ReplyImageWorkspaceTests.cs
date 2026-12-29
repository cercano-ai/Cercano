using Xunit;

namespace Cercano.Desktop.Tests;

[Collection("Image decoder")]
public sealed class ReplyImageWorkspaceTests : IDisposable
{
    static ReplyImageWorkspaceTests() => Avalonia.Skia.SkiaPlatform.Initialize();

    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("cercano-image-workspace-");

    [Theory]
    [InlineData("root")]
    [InlineData("ancestor")]
    [InlineData("directory")]
    [InlineData("leaf")]
    public async Task MarkdownImageLinkRejectsSymlinksWithoutReplacingCurrentPreview(string link)
    {
        // Creating symlinks on Windows can require privileges the runner lacks.
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        var fixture = PhysicalFolder(temp);
        var workspace = Directory.CreateDirectory(Path.Combine(fixture, "workspace")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(fixture, "outside", "nested")).FullName;
        var insidePng = ReplyImageTests.Encode(2, 2);
        File.WriteAllBytes(Path.Combine(workspace, "inside.png"), insidePng);
        var outsideImage = Path.Combine(outside, "outside.png");
        File.WriteAllBytes(outsideImage, ReplyImageTests.Encode(3, 3));

        var vm = new WorkspaceViewModel { Selected = new("test", "test", "", "") };
        var row = new TranscriptRow("row", TranscriptKind.Assistant, "Synthetic image links");
        vm.Transcript.Append(row);
        vm.Transcript.DevWorkDir = workspace;
        await vm.OpenMarkdownLinkAsync(row, "inside.png");
        var before = Assert.Single(vm.PreviewTabs);
        Assert.Equal(insidePng, vm.PreviewImage?.Data);

        var alias = Path.Combine(fixture, "alias");
        var reference = "outside.png";
        switch (link)
        {
            case "root":
                Directory.CreateSymbolicLink(alias, outside);
                vm.Transcript.DevWorkDir = alias;
                break;
            case "ancestor":
                Directory.CreateSymbolicLink(alias, Path.GetDirectoryName(outside)!);
                vm.Transcript.DevWorkDir = Path.Combine(alias, "nested");
                break;
            case "directory":
                Directory.CreateSymbolicLink(Path.Combine(workspace, "alias"), outside);
                reference = "alias/outside.png";
                break;
            case "leaf":
                File.CreateSymbolicLink(Path.Combine(workspace, reference), outsideImage);
                break;
        }

        await vm.OpenMarkdownLinkAsync(row, reference);
        Assert.Same(before, Assert.Single(vm.PreviewTabs));
        Assert.Equal(insidePng, vm.PreviewImage?.Data);
        Assert.Contains("Could not open workspace image", vm.Status);
    }

    [Fact]
    public async Task ReplyImageReaderKeepsContentValidationByteLimitAndCancellation()
    {
        var folder = PhysicalFolder(temp);
        var nested = Directory.CreateDirectory(Path.Combine(folder, "sub folder")).FullName;
        var png = ReplyImageTests.Encode(2, 2);
        File.WriteAllBytes(Path.Combine(nested, "image.jpg"), png);
        File.WriteAllBytes(Path.Combine(nested, "wrong.png"), "not an image"u8.ToArray());
        File.WriteAllBytes(Path.Combine(nested, "corrupt.png"), png[..8]);
        File.WriteAllBytes(Path.Combine(nested, "oversized.png"), png);
        using (var oversized = File.OpenWrite(Path.Combine(nested, "oversized.png")))
            oversized.SetLength((20 << 20) + 1);
        Directory.CreateDirectory(Path.Combine(nested, "directory.png"));

        var image = await ReplyImages.ReadAsync(folder, "sub folder/image.jpg", default);
        Assert.NotNull(image);
        Assert.Equal("image/png", image.MediaType);
        Assert.Equal(png, image.Data);
        foreach (var name in new[] { "wrong.png", "corrupt.png", "oversized.png", "directory.png", "missing.png" })
            Assert.Null(await ReplyImages.ReadAsync(folder, $"sub folder/{name}", default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ReplyImages.ReadAsync(folder, "sub folder/image.jpg", new CancellationToken(canceled: true)));
    }

    // A macOS temp path can have /var as an ancestor. Only test our own links.
    private static string PhysicalFolder(DirectoryInfo dir) => OperatingSystem.IsWindows() ? dir.FullName :
        dir.ResolveLinkTarget(returnFinalTarget: true)?.FullName ??
        (dir.Parent is { } parent ? Path.Combine(PhysicalFolder(parent), dir.Name) : dir.FullName);

    public void Dispose() => temp.Delete(recursive: true);
}
