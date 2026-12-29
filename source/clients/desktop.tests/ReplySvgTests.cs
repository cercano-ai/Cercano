using Cercano.Desktop.TestFixtures;
using SkiaSharp;
using Xunit;

namespace Cercano.Desktop.Tests;

[Collection("Image decoder")]
public sealed class ReplySvgTests
{
    private const string Diagram = """
        <svg xmlns="http://www.w3.org/2000/svg" width="20" height="12">
          <defs><style>.panel{fill:red}.panel{fill:blue}</style>
            <rect id="panel" class="panel" width="10" height="8"/></defs>
          <use href="#panel" x="2" y="1"/>
        </svg>
        """;

    [Fact]
    public async Task OutsideFileUriRequiresActivationAndRasterizesLocalReuse()
    {
        var folder = WorkspaceTestFolder.Create("cercano-svg-");
        try
        {
            var workspace = folder.CreateSubdirectory("workspace").FullName;
            var path = Path.Combine(folder.FullName, "a diagram.svg");
            File.WriteAllText(path, Diagram);
            var uri = new Uri(path).AbsoluteUri;
            Assert.Null(await ReplyImages.ReadAsync(workspace, uri, default));
            var image = await ReplyImages.ReadAsync(workspace, uri, default, explicitClick: true);
            Assert.NotNull(image);
            Assert.Equal("image/png", image.MediaType);
            using var pixels = SKBitmap.Decode(image.Data);
            Assert.Equal(SKColors.Blue, pixels.GetPixel(4, 4));
            Assert.Equal(0, pixels.GetPixel(0, 0).Alpha);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("<script>ignored</script>")]
    [InlineData("<rect onload='ignored' width='10' height='10'/>")]
    [InlineData("<image href='file:///tmp/private.png'/>")]
    [InlineData("<use href='https://example.invalid/x.svg#panel'/>")]
    [InlineData("<style>@import 'https://example.invalid/x.css';</style>")]
    [InlineData("<rect width='10' height='10' fill='url(https://example.invalid/image)'/>")]
    [InlineData("<defs><use id='loop' href='#loop'/></defs><use href='#loop'/>")]
    [InlineData("<?xml-stylesheet href='https://example.invalid/x.css'?>")]
    public async Task ActiveExternalOrUnboundedSvgFallsBack(string content) => await Reject(
        $"<svg xmlns='http://www.w3.org/2000/svg' width='20' height='20'>{content}</svg>");

    [Fact]
    public Task DtdFallsBack() => Reject("<!DOCTYPE svg>" + Diagram);

    [Fact]
    public Task OversizeInputFallsBack() => Reject(Diagram + new string(' ', 256 * 1024));

    [Fact]
    public async Task ExplicitFileUriDoesNotFollowSymbolicLinks()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        var folder = WorkspaceTestFolder.Create("cercano-svg-");
        try
        {
            var path = Path.Combine(folder.FullName, "source.svg");
            var alias = Path.Combine(folder.FullName, "alias.svg");
            File.WriteAllText(path, Diagram);
            File.CreateSymbolicLink(alias, path);
            Assert.Null(await ReplyImages.ReadAsync("", new Uri(alias).AbsoluteUri, default, explicitClick: true));
        }
        finally { folder.Delete(recursive: true); }
    }

    private static async Task Reject(string svg)
    {
        var folder = WorkspaceTestFolder.Create("cercano-svg-");
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "test.svg"), svg);
            Assert.Null(await ReplyImages.ReadAsync(folder.FullName, "test.svg", default));
        }
        finally { folder.Delete(recursive: true); }
    }
}
