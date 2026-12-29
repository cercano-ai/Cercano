using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Cercano.Desktop.TestFixtures;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class DocumentPreviewWindowTests
{
    [AvaloniaFact]
    public async Task SourceAndMarkdownShareTabsAndRestoreScrollWithoutMovingFocus()
    {
        var vm = new WorkspaceViewModel { Selected = new("chat", "chat", "", "") };
        var row = new TranscriptRow("row", TranscriptKind.Assistant, "[source](sample.cs#L42)");
        vm.Transcript.Append(row);
        vm.Transcript.DevWorkDir = Path.GetFullPath("synthetic workspace");
        var source = string.Join("\n", Enumerable.Range(1, 200).Select(n => $"int value{n} = {n};"));
        var markdown = string.Join("\n\n", Enumerable.Range(1, 120).Select(n => $"## Section {n}"));
        vm.MarkdownDocumentReader = (_, path, _) => Task.FromResult<WorkspaceDocument?>(path switch
        {
            "notes.md#L79" => new("notes.md", markdown, 79, true),
            "sample.cs:100" => new("sample.cs", source, 100, false),
            _ => new("sample.cs", source, 42, false)
        });
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            var focus = window.FindControl<Button>("PreviewToggle")!;
            focus.Focus();
            var pane = window.FindControl<DocumentPreviewSurface>("DocumentPreview")!;
            await vm.OpenMarkdownLinkAsync(row, "sample.cs#L42");
            Layout(window);
            Assert.True(pane.IsEffectivelyVisible);
            Assert.False(window.FindControl<ImageSurface>("PreviewSurface")!.IsEffectivelyVisible);
            Assert.Same(focus, window.FocusManager!.GetFocusedElement());
            var sourceTab = Assert.Single(vm.PreviewTabs);
            var scroller = Assert.IsType<ScrollViewer>(pane.Content);
            var block = Assert.IsType<ToolDetailBlock>(Assert.IsType<Border>(scroller.Content).Child);
            Assert.NotNull(block.Display!.Segments);
            Assert.True(scroller.Offset.Y > 250, $"line 42: offset {scroller.Offset}");
            var line42 = scroller.Offset.Y;

            await vm.OpenMarkdownLinkAsync(row, "sample.cs:100");
            Layout(window);
            Assert.Same(sourceTab, Assert.Single(vm.PreviewTabs));
            Assert.True(scroller.Offset.Y > line42 + 300, $"line 100: offset {scroller.Offset}");
            scroller.Offset = new Vector(0, 310);
            Layout(window);

            await vm.OpenMarkdownLinkAsync(row, "notes.md#L79");
            Layout(window);
            Assert.Equal(2, vm.PreviewTabs.Count);
            Assert.False(sourceTab.Active);
            var markdownTab = vm.PreviewTabs[1];
            var markdownScroll = Assert.IsType<ScrollViewer>(pane.Content);
            Assert.IsType<StackPanel>(Assert.IsType<Border>(markdownScroll.Content).Child);
            Assert.True(markdownScroll.Offset.Y > 400, $"Markdown anchor: offset {markdownScroll.Offset}");
            vm.ClosePreviewTab(markdownTab);
            Layout(window);
            Assert.True(sourceTab.Active);
            Assert.Equal(310, Assert.IsType<ScrollViewer>(pane.Content).Offset.Y);
            Assert.Same(focus, window.FocusManager!.GetFocusedElement());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task RelativeRasterLinkReusesExistingImagePreview()
    {
        var folder = WorkspaceTestFolder.Create("cercano-link-image-");
        try
        {
            var vm = new WorkspaceViewModel { Selected = new("chat", "chat", "", "") };
            var row = new TranscriptRow("row", TranscriptKind.Assistant, "[image](sample.png)");
            vm.Transcript.Append(row);
            vm.Transcript.DevWorkDir = folder.FullName;
            using var bitmap = new SkiaSharp.SKBitmap(16, 12);
            bitmap.Erase(SkiaSharp.SKColors.Teal);
            using var png = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "sample.png"), png.ToArray());

            await vm.OpenMarkdownLinkAsync(row, "sample.png");
            var tab = Assert.Single(vm.PreviewTabs);
            Assert.True(tab.IsImage);
            Assert.Equal("image/png", vm.PreviewImage!.MediaType);
            Assert.Null(vm.PreviewDocument);
            await vm.OpenMarkdownLinkAsync(row, "sample.png");
            Assert.Same(tab, Assert.Single(vm.PreviewTabs));
            vm.ClosePreviewTab(tab);
            Assert.Null(vm.PreviewImage);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static void Layout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }
}
