using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using SkiaSharp;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class MainWindowTests
{
    private const int PngWidth = 640;
    private const int PngHeight = 320;
    private static readonly SKColor PngColor = new(228, 35, 139);

    [AvaloniaFact]
    public async Task RealizedHistoryImageCanBePreviewedZoomedRestoredAndCleared()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var agent = new HistorySession();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", timeout.Token);
        model.ToggleProject(""); // Open the folded No project group to click its chats.
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            var preview = Named<ImageSurface>(window, "PreviewSurface");
            var previewImage = Descendant<Image>(preview);
            var scroll = Descendant<ScrollViewer>(preview);
            Assert.Null(previewImage.Source);

            await OpenChatAsync(window, model, "Image chat", timeout.Token);
            var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                b => AutomationProperties.GetName(b) == "Preview attached image");
            Assert.IsType<StackPanel>(button.Parent, exactMatch: true);
            var row = (StackPanel)button.Parent!;
            Assert.Collection(row.Children.Skip(1),
                control => Assert.Equal("Before PNG", Assert.IsType<SelectableTextBlock>(control).Text),
                control => Assert.Same(button, control),
                control => Assert.Equal("After PNG", Assert.IsType<SelectableTextBlock>(control).Text));

            var thumbnail = Assert.IsType<ImageSurface>(button.Content);
            var thumbnailImage = Descendant<Image>(thumbnail);
            var thumbnailBitmap = await WaitForBitmapAsync(window, thumbnailImage, "thumbnail", timeout.Token);
            Assert.Equal(new PixelSize(192, 96), thumbnailBitmap.PixelSize);
            AssertRenderedPixel(window, thumbnailImage);

            Click(window, button);
            Assert.Same(thumbnail.Block, preview.Block);
            Assert.Same(model.PreviewImage, preview.Block);
            var full = await WaitForBitmapAsync(window, previewImage, "selected preview", timeout.Token);
            Assert.NotSame(thumbnailBitmap, full);
            Assert.Equal(new PixelSize(PngWidth, PngHeight), full.PixelSize);
            AssertRenderedPixel(window, previewImage);
            AssertFit(previewImage, scroll);

            Click(window, ButtonNamed(window, "Preview at 100%"));
            Assert.Equal(Stretch.None, previewImage.Stretch);
            Assert.Equal(ScrollBarVisibility.Auto, scroll.HorizontalScrollBarVisibility);
            Assert.Equal(ScrollBarVisibility.Auto, scroll.VerticalScrollBarVisibility);
            Assert.Equal(new Size(PngWidth, PngHeight), previewImage.Bounds.Size);
            Assert.True(scroll.Extent.Width > scroll.Viewport.Width);
            scroll.Offset = new Vector(50, 0);
            Assert.True(scroll.Offset.X > 0);

            Click(window, ButtonNamed(window, "Fit preview"));
            AssertFit(previewImage, scroll);
            Assert.Same(full, previewImage.Source);

            await OpenChatAsync(window, model, "Other chat", timeout.Token);
            Assert.Contains(window.GetVisualDescendants().OfType<SelectableTextBlock>(),
                t => RenderedText(t) == "Other history");
            AssertEmptyPreview(model, preview, previewImage);

            await OpenChatAsync(window, model, "Image chat", timeout.Token);
            var restored = await WaitForBitmapAsync(window, previewImage, "restored preview", timeout.Token);
            Assert.NotSame(full, restored);
            Assert.Equal(new PixelSize(PngWidth, PngHeight), restored.PixelSize);
            AssertRenderedPixel(window, previewImage);
            AssertFit(previewImage, scroll);

            Click(window, Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                b => AutomationProperties.GetName(b) == "Close image tab"));
            AssertEmptyPreview(model, preview, previewImage);
            await OpenChatAsync(window, model, "Other chat", timeout.Token);
            await OpenChatAsync(window, model, "Image chat", timeout.Token);
            AssertEmptyPreview(model, preview, previewImage);
        }
        finally
        {
            timeout.Cancel();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ProjectHeadersCollapseOnlyTheirGroupAndSearchTemporarilyRevealsMatches()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var activity = DateTimeOffset.UtcNow;
        using var agent = new HistorySession(chats:
        [
            new("image", "Image chat", "Project A", "", activity),
            new("other", "Other chat", "Project A", "", activity),
            new("pin", "Pinned chat", "Project A", "", activity),
            new("unassigned", "Unassigned chat", "", "", activity)
        ]);
        var root = Directory.CreateTempSubdirectory("desktop-sidebar-");
        var path = Path.Combine(root.FullName, "navigation.json");
        var model = new WorkspaceViewModel();
        var window = new MainWindow { DataContext = model, Width = 1440 };
        try
        {
            await model.LoadAsync(agent, "fixture", timeout.Token);
            await model.ConfigureNavigationAsync("fixture", new ChatNavigation(path));
            // Folders start folded: nothing is saved until the user explicitly opens one.
            Assert.True(model.Sidebar.Single(e => e.ProjectKey == "Project A").Collapsed);
            Assert.True(model.Sidebar.Single(e => e.ProjectKey == "").Collapsed);
            Assert.False(File.Exists(path));
            model.ToggleProject("Project A");
            model.ToggleProject("");
            Assert.Equal(["Project A", ""], new ChatNavigation(path).Get(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("fixture")))).ExpandedProjects);
            model.Sidebar.Single(e => e.Chat?.Id == "pin").TogglePin();
            model.Sidebar.Single(e => e.Chat?.Id == "other").Open();
            await model.HistoryLoaded.WaitAsync(timeout.Token);
            model.Selected = model.Chats.Single(c => c.Id == "image");
            await model.HistoryLoaded.WaitAsync(timeout.Token);
            model.Draft = "Keep this draft";
            var selected = model.Selected;
            var transcript = model.Transcript;
            var preferences = File.ReadAllText(path);

            window.Show();
            var pane = Named<Grid>(window, "ProjectsPane");
            var search = Descendant<TextBox>(pane);
            Assert.Equal(1, CountChatButtons("Image chat"));
            Assert.Equal(2, CountChatButtons("Other chat"));
            Click(window, Header("Collapse Project A"));
            Assert.Equal(0, CountChatButtons("Image chat"));
            Assert.Equal(1, CountChatButtons("Other chat")); // Still in Recents.
            Assert.Equal(1, CountChatButtons("Pinned chat"));
            Assert.Equal(1, CountChatButtons("Unassigned chat"));
            Click(window, Header("Collapse No project"));
            Assert.Equal(0, CountChatButtons("Unassigned chat"));
            Assert.Empty(SavedExpanded());
            var folded = File.ReadAllText(path);

            search.Text = "Image";
            Assert.Equal(1, CountChatButtons("Image chat"));
            Assert.Equal(0, CountChatButtons("Other chat"));
            Assert.DoesNotContain(model.Sidebar, e => e.Label == "RECENTS");
            Assert.NotNull(Header("Collapse Project A"));
            search.Text = "";
            Assert.Equal(0, CountChatButtons("Image chat"));
            Assert.Equal(folded, File.ReadAllText(path)); // Search never rewrites preferences.
            Click(window, Header("Expand Project A"));
            Assert.Equal(1, CountChatButtons("Image chat"));
            Assert.Equal(2, CountChatButtons("Other chat"));
            Assert.Equal(0, CountChatButtons("Unassigned chat"));
            Assert.Same(selected, model.Selected);
            Assert.Same(transcript, model.Transcript);
            Assert.Equal("Keep this draft", model.Draft);

            // Only the explicitly opened project is saved; pins and recents are unchanged,
            // no legacy Collapsed list is written, and no titles or paths are written.
            using (var before = JsonDocument.Parse(preferences))
            {
                var original = Assert.Single(before.RootElement.EnumerateObject()).Value;
                Assert.False(original.TryGetProperty("Collapsed", out _));
                Assert.False(SavedAgent().TryGetProperty("Collapsed", out _));
                var current = SavedAgent();
                Assert.Equal(original.GetProperty("Pins").GetRawText(), current.GetProperty("Pins").GetRawText());
                Assert.Equal(original.GetProperty("Recents").GetRawText(), current.GetProperty("Recents").GetRawText());
            }
            Assert.Equal(["Project A"], SavedExpanded());
            var saved = File.ReadAllText(path);
            foreach (var title in new[] { "Image chat", "Other chat", "Pinned chat", "Unassigned chat", "No project" })
                Assert.DoesNotContain(title, saved);
            Assert.DoesNotContain(root.FullName, saved);
            Assert.DoesNotContain("fixture", saved);

            var otherWindowModel = new WorkspaceViewModel();
            await otherWindowModel.LoadAsync(agent, "fixture", timeout.Token);
            await otherWindowModel.ConfigureNavigationAsync("fixture", new ChatNavigation(path));
            Assert.DoesNotContain(otherWindowModel.Sidebar, e => e.Chat?.Id == "unassigned");
            Assert.Contains(otherWindowModel.Sidebar, e => e.ProjectKey == "" && e.Collapsed);
            Assert.Contains(otherWindowModel.Sidebar, e => e.ProjectKey == "Project A" && !e.Collapsed);
            Assert.Contains(otherWindowModel.Sidebar, e => e.Chat?.Id == "image");

            JsonElement SavedAgent()
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                return Assert.Single(document.RootElement.EnumerateObject()).Value.Clone();
            }
            string[] SavedExpanded() => SavedAgent().TryGetProperty("Expanded", out var expanded)
                ? expanded.EnumerateArray().Select(e => e.GetString()!).ToArray() : [];

            IEnumerable<Button> VisibleButtons()
            {
                window.UpdateLayout();
                return pane.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible);
            }
            Button Header(string action) => Assert.Single(VisibleButtons(), b => AutomationProperties.GetName(b) == action);
            int CountChatButtons(string title) => VisibleButtons().Count(b => b.Content is TextBlock text && text.Text == title);
        }
        finally
        {
            window.Close();
            root.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public void ResizingUpdatesBothPaneTogglesAndRespectsManualOverrides()
    {
        var window = new MainWindow { DataContext = new WorkspaceViewModel() };
        window.Show();
        try
        {
            var projectsToggle = Named<ToggleButton>(window, "ProjectsToggle");
            var previewToggle = Named<ToggleButton>(window, "PreviewToggle");
            var columns = Named<Grid>(window, "WorkspaceGrid").ColumnDefinitions;
            var composer = Named<ChatEditor>(window, "Composer");
            var transcript = VisibleHistory(window);

            AssertPanes(projects: true, preview: true);
            Resize(1050);
            AssertPanes(projects: false, preview: true);
            Resize(800);
            AssertPanes(projects: false, preview: false);

            Click(window, previewToggle);
            AssertPanes(projects: false, preview: true);
            Click(window, projectsToggle);
            AssertPanes(projects: true, preview: true);
            Click(window, projectsToggle);
            Click(window, previewToggle);
            AssertPanes(projects: false, preview: false);

            Resize(1440);
            AssertPanes(projects: true, preview: true);
            Click(window, previewToggle);
            AssertPanes(projects: true, preview: false);
            Resize(1300);
            AssertPanes(projects: true, preview: false);
            Click(window, previewToggle);
            AssertPanes(projects: true, preview: true);
            Resize(800);
            AssertPanes(projects: false, preview: false);
            Assert.Same(composer, Named<ChatEditor>(window, "Composer"));
            Assert.Same(transcript, VisibleHistory(window));

            void Resize(double width)
            {
                window.Width = width;
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.Equal(width, window.ClientSize.Width);
            }

            void AssertPanes(bool projects, bool preview)
            {
                Assert.Equal(projects, projectsToggle.IsChecked);
                Assert.Equal(preview, previewToggle.IsChecked);
                AssertPane("ProjectsPane", "ProjectsSplitter", 0, 1, projects);
                AssertPane("PreviewPane", "PreviewSplitter", 4, 3, preview);
            }

            void AssertPane(string pane, string splitter, int paneColumn, int dividerColumn, bool visible)
            {
                Assert.Equal(visible, Named<Control>(window, pane).IsVisible);
                if (visible)
                {
                    var bounds = Named<GridSplitter>(window, splitter).Bounds;
                    Assert.Equal(columns[dividerColumn].ActualWidth, bounds.Width);
                    Assert.Equal(columns.Take(dividerColumn).Sum(c => c.ActualWidth), bounds.X);
                }
                Assert.Equal(visible, Named<GridSplitter>(window, splitter).IsVisible);
                Assert.Equal(visible, columns[paneColumn].ActualWidth > 0);
                Assert.Equal(visible ? PaneLayout.SplitterWidth : 0, columns[dividerColumn].ActualWidth);
            }
        }
        finally { window.Close(); }
    }

    private static void AssertEmptyPreview(WorkspaceViewModel model, ImageSurface surface, Image image)
    {
        Assert.Null(model.PreviewImage);
        Assert.Null(surface.Block);
        Assert.Null(image.Source);
        Assert.Equal("Select an image to preview it.", Descendant<TextBlock>(surface).Text);
    }

    private static void AssertFit(Image image, ScrollViewer scroll)
    {
        Assert.Equal(Stretch.Uniform, image.Stretch);
        Assert.Equal(ScrollBarVisibility.Disabled, scroll.HorizontalScrollBarVisibility);
        Assert.Equal(ScrollBarVisibility.Disabled, scroll.VerticalScrollBarVisibility);
        Assert.Equal(default, scroll.Offset);
        Assert.InRange(image.Bounds.Width, 1, PngWidth - 1);
    }

    private static async Task OpenChatAsync(MainWindow window, WorkspaceViewModel model, string title, CancellationToken token)
    {
        window.UpdateLayout();
        Click(window, Assert.Single(window.GetVisualDescendants().OfType<Button>(),
            b => b.Content is TextBlock text && text.Text == title));
        Assert.Equal(title, model.Selected?.Title);
        await model.HistoryLoaded.WaitAsync(token);
        window.UpdateLayout();
    }

    private static async Task<Bitmap> WaitForBitmapAsync(MainWindow window, Image image, string description, CancellationToken token)
    {
        // Worker decoding must be allowed to post its continuation back to Avalonia's UI thread.
        var elapsed = Stopwatch.StartNew();
        while (image.Source is null && elapsed.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(15, token);
        Assert.True(image.Source is Bitmap, $"The {description} did not acquire a real bitmap (source: {image.Source}).");
        window.UpdateLayout();
        return Assert.IsAssignableFrom<Bitmap>(image.Source);
    }

    private static void AssertRenderedPixel(MainWindow window, Image image)
    {
        var point = CenterInWindow(window, image);
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        using var encoded = new MemoryStream();
        frame.Save(encoded, PngBitmapEncoderOptions.Default);
        encoded.Position = 0;
        using var pixels = SKBitmap.Decode(encoded);
        Assert.NotNull(pixels);
        var scale = window.RenderScaling;
        Assert.Equal(PngColor, pixels.GetPixel((int)(point.X * scale), (int)(point.Y * scale)));
    }

    private static void Click(MainWindow window, Control control)
    {
        var point = CenterInWindow(window, control);
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        window.UpdateLayout();
    }

    private static Point CenterInWindow(MainWindow window, Control control)
    {
        Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0, $"{control} must be arranged.");
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.True(point.HasValue, $"{control} must be attached to the window.");
        return point.Value;
    }

    private static T Named<T>(MainWindow window, string name) where T : Control =>
        Assert.IsAssignableFrom<T>(window.FindControl<T>(name));

    private static HistoryView VisibleHistory(MainWindow window) =>
        Assert.Single(window.GetVisualDescendants().OfType<HistoryView>(), view => view.IsEffectivelyVisible);

    private static T Descendant<T>(Control control) where T : Control =>
        Assert.Single(control.GetVisualDescendants().OfType<T>());

    // Markdown prose renders as inline runs; plain rows keep the Text property.
    private static string? RenderedText(SelectableTextBlock text) =>
        text.Inlines is { Count: > 0 } inlines
            ? string.Concat(inlines.OfType<Run>().Select(run => run.Text))
            : text.Text;

    private static Button ButtonNamed(MainWindow window, string name) =>
        Assert.Single(window.GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == name);

    private static Button ButtonWithText(MainWindow window, string text) =>
        Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, text));

    [AvaloniaFact]
    public async Task OnlyMissingImageOffersReplacement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var agent = new HistorySession(true);
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", timeout.Token);
        model.ToggleProject("");
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await OpenChatAsync(window, model, "Image chat", timeout.Token);
            Assert.True(ButtonWithText(window, "Attach replacement to draft…").IsEffectivelyVisible);
        }
        finally { window.Close(); }
    }

    private sealed class HistorySession(bool missing = false, IReadOnlyList<ChatSummary>? chats = null) : IAgentSession
    {
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(chats ?? [new("image", "Image chat", "", ""), new("other", "Other chat", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            yield return new(false, [id switch
            {
                "image" => new() { Id = "image-turn", Role = "user", ContentJson = missing
                    ? """[{"type":"text","text":"[Image unavailable]"},{"type":"image"}]""" : ImageContent() },
                "other" => new() { Id = "other-turn", Role = "assistant", Content = "Other history" },
                _ => throw new ArgumentOutOfRangeException(nameof(id), id, null)
            }]);
        }

        private static string ImageContent()
        {
            using var bitmap = new SKBitmap(PngWidth, PngHeight);
            bitmap.Erase(PngColor);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return JsonSerializer.Serialize<object[]>([
                new { type = "text", text = "Before PNG" },
                new { type = "image", media_type = "image/png", image_data = Convert.ToBase64String(png.ToArray()) },
                new { type = "text", text = "After PNG" }
            ]);
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
