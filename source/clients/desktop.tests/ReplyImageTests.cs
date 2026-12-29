using Cercano.Desktop.TestFixtures;
using Xunit;

namespace Cercano.Desktop.Tests;

/// Assistant reply images (Markdown image references and saved image blocks)
/// must open in the existing preview pane.
[Collection("Image decoder")]
public sealed class ReplyImageTests
{
    static ReplyImageTests() => Avalonia.Skia.SkiaPlatform.Initialize();

    private const string Reference = "docs/features/desktop/transcript/B.png";
    private static readonly byte[] Png = Encode(4, 3);
    private static readonly byte[] Png2 = Encode(5, 2);

    internal static byte[] Encode(int width, int height)
    {
        using var pixels = new SkiaSharp.SKBitmap(width, height);
        pixels.Erase(SkiaSharp.SKColors.Orange);
        using var png = pixels.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    [Fact]
    public void MarkdownImageInReplyIsNotLeftAsLiteralSource()
    {
        var paragraph = Assert.IsType<MarkdownParagraph>(Assert.Single(
            MarkdownText.Parse($"See ![Compact activity]({Reference}) here")));
        Assert.DoesNotContain(paragraph.Runs, run => run.Text.Contains("!["));
        Assert.Equal(new MarkdownRun("Compact activity", Link: true, Url: Reference, Image: true), paragraph.Runs[1]);
    }

    [Theory]
    [InlineData("https://example.test/x.png")]
    [InlineData("/etc/x.png")]
    [InlineData("../x.png")]
    [InlineData("a/../../x.png")]
    [InlineData("C:/x.png")]
    [InlineData("file.txt")]
    [InlineData("~/x.png")]
    public void UnsafeReferencesStayLiteralAndNeverResolve(string target)
    {
        Assert.False(ReplyImages.IsLocalReference(target));
        var paragraph = Assert.IsType<MarkdownParagraph>(Assert.Single(MarkdownText.Parse($"![x]({target})")));
        Assert.DoesNotContain(paragraph.Runs, run => run.Image);
    }

    [Fact]
    public async Task SavedAssistantImageBlockOpensInPreview()
    {
        using var session = new History(new HistoryPage(false, [
            new() { Id = "reply", Role = "assistant", Content = "Here it is", ContentJson = """
                [{"type":"text","text":"Here it is"},{"type":"image","media_type":"image/png","image_data":"AQ=="}]
                """ }
        ]));
        var vm = await OpenAsync(session);

        var row = vm.Transcript[0];
        Assert.Equal(TranscriptKind.Assistant, row.Kind);
        Assert.Equal("Here it is", row.Text);
        var image = Assert.Single(row.Blocks!); // text stays in the Markdown body only
        row.OpenImage(0);
        Assert.Same(image, vm.PreviewImage);
        Assert.Single(vm.PreviewTabs);
    }

    [Fact]
    public async Task ReplyImageReferencesSwitchPreviewInPlaceForLiveAndSavedRows()
    {
        var folder = WorkspaceTestFolder.Create("cercano-reply-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "docs/features/desktop/transcript"));
            File.WriteAllBytes(Path.Combine(folder, Reference), Png);
            File.WriteAllBytes(Path.Combine(folder, "other.png"), Png2);
            using var session = new History(new HistoryPage(false, [
                new() { Id = "saved", Role = "assistant", Content = $"![Compact activity]({Reference})" }
            ]));
            var vm = await OpenAsync(session);
            vm.Transcript.DevWorkDir = folder;
            var saved = vm.Transcript[0];
            var live = new TranscriptRow("live", TranscriptKind.Assistant, "![other](other.png)", streaming: true);
            vm.Transcript.Append(live);

            await vm.OpenReplyImage(saved, Reference);
            Assert.Equal(Png, vm.PreviewImage!.Data);
            await vm.OpenReplyImage(live, "other.png");
            Assert.Equal(Png2, vm.PreviewImage!.Data);
            Assert.Equal(2, vm.PreviewTabs.Count);
            // Re-clicking the first image re-activates its tab instead of adding one.
            await vm.OpenReplyImage(saved, Reference);
            Assert.Equal(Png, vm.PreviewImage!.Data);
            Assert.Equal(2, vm.PreviewTabs.Count);
            Assert.True(vm.PreviewTabs[0].Active);

            vm.ClosePreviewTab(vm.PreviewTabs[0]);
            Assert.Equal(Png2, vm.PreviewImage!.Data);

            // Unsafe or missing references never open anything.
            var before = vm.PreviewImage;
            await vm.OpenReplyImage(live, "../outside.png");
            await vm.OpenReplyImage(live, "missing.png");
            Assert.Same(before, vm.PreviewImage);
            Assert.Single(vm.PreviewTabs);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void WorkspacePathMatchesOnlyTheFixedMacTempAlias()
    {
        if (!OperatingSystem.IsMacOS()) return;
        Assert.Equal("a.png", ReplyImages.WorkspacePath("/private/tmp/ws", "file:///tmp/ws/a.png"));
        Assert.Equal("a.png", ReplyImages.WorkspacePath("/tmp/ws", "file:///private/tmp/ws/a.png"));
        Assert.Null(ReplyImages.WorkspacePath("/tmp/ws", "file:///tmp/ws-other/a.png"));
        Assert.Null(ReplyImages.WorkspacePath("/tmp/ws", "file:///tmp/a.png"));
    }

    [Fact]
    public async Task SymlinkedFolderCannotEscapeWorkingFolder()
    {
        if (OperatingSystem.IsWindows()) return;
        var folder = WorkspaceTestFolder.Create("cercano-reply-").FullName;
        var outside = Directory.CreateTempSubdirectory("cercano-outside-").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(outside, "x.png"), Png);
            Directory.CreateSymbolicLink(Path.Combine(folder, "link"), outside);
            Assert.Null(await ReplyImages.ReadAsync(folder, "link/x.png", default));
            File.WriteAllBytes(Path.Combine(folder, "x.png"), Png);
            var image = await ReplyImages.ReadAsync(folder, "x.png", default);
            Assert.NotNull(image);
            Assert.Equal(Png, image.Data);
        }
        finally { Directory.Delete(folder, true); Directory.Delete(outside, true); }
    }

    private static async Task<WorkspaceViewModel> OpenAsync(History session)
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        vm.Selected = new ChatSummary("saved", "saved", "", "");
        await vm.HistoryLoaded;
        return vm;
    }

    internal sealed class History(params HistoryPage[] pages) : IAgentSession
    {
        public void Dispose() { }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            foreach (var page in pages) yield return page;
        }
    }
}
