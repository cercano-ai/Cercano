using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Wire = global::Agent;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// "Examine in preview" opens a folded run of tool calls in the right preview pane,
// independent of inline expansion, chat selection and the other chats' previews.
public sealed class ToolPreviewWindowTests
{
    [AvaloniaFact]
    public async Task ExamineShowsOrderedCallsWithoutExpandingTheGroup()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var agent = new Session();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", timeout.Token);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await OpenChatAsync(window, model, "Tools", timeout.Token);
            var chat = model.Selected;
            var summary = model.Transcript.Display[1];
            Assert.True(summary.IsToolGroup);
            Assert.False(summary.Expanded);

            Click(window, Examine(window));

            // The main transcript is unchanged: same chat, group still folded, no call expanded.
            Assert.Same(chat, model.Selected);
            Assert.False(summary.Expanded);
            Assert.Empty(model.Transcript.ExpandedToolGroups);
            Assert.All(Enumerable.Range(0, model.Transcript.Count).Select(i => model.Transcript[i]), r => Assert.False(r.Expanded));
            Assert.DoesNotContain(VisibleHistory(window).GetVisualDescendants().OfType<ToggleButton>(),
                b => AutomationProperties.GetName(b) == "Toggle tool detail");

            // The preview pane lists the calls in order with their status.
            var pane = ToolPane(window);
            Assert.True(pane.IsEffectivelyVisible);
            Assert.False(window.FindControl<ImageSurface>("PreviewSurface")!.IsEffectivelyVisible);
            var tab = Assert.Single(model.PreviewTabs);
            Assert.True(tab.Active);
            var headings = Texts(pane, "Tool call");
            Assert.Equal(["1. Read · 3 lines", "2. Read · 9 lines", "3. Edit · Completed"], headings);
            Assert.Equal(3, Texts(pane, "Tool call status").Count);

            // Details load on demand in the pane only.
            Click(window, Buttons(pane, "Toggle call details")[1]);
            await WaitAsync(() => Texts(pane, "Tool call details").Any(t => t.Contains("b.txt")), timeout.Token);
            Assert.Equal(["ub"], agent.Requested);
            Assert.All(Enumerable.Range(0, model.Transcript.Count).Select(i => model.Transcript[i]), r => Assert.False(r.Expanded));
            Assert.False(summary.Expanded);
            Assert.DoesNotContain(Texts(pane, "Raw tool output"), t => t.Contains("line 40"));

            // Raw output is a separate, on-demand reveal of the full result.
            Click(window, Assert.Single(Buttons(pane, "Toggle raw output")));
            Assert.Contains(Texts(pane, "Raw tool output"), t => t.Contains("line 40"));
            Assert.False(summary.Expanded);

            // Expanding the group inline later leaves the preview as it was.
            model.ToggleToolGroup(summary);
            window.UpdateLayout();
            Assert.True(pane.IsEffectivelyVisible);
            Assert.Equal(3, Texts(pane, "Tool call").Count);
            Assert.Same(chat, model.Selected);
        }
        finally
        {
            timeout.Cancel();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ExamineRevealsAHiddenPreviewPane()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var agent = new Session();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", timeout.Token);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await OpenChatAsync(window, model, "Tools", timeout.Token);
            window.Width = 800; // narrow: the preview pane auto-hides
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.False(window.FindControl<Grid>("PreviewPane")!.IsVisible);
            Click(window, Examine(window));
            Assert.True(window.FindControl<Grid>("PreviewPane")!.IsVisible);
            Assert.True(window.FindControl<ToggleButton>("PreviewToggle")!.IsChecked);
            Assert.True(ToolPane(window).IsEffectivelyVisible);
            Assert.False(model.Transcript.Display[1].Expanded);
        }
        finally
        {
            timeout.Cancel();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ToolAndImagePreviewsSwitchByTab()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var agent = new Session();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", timeout.Token);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await OpenChatAsync(window, model, "Tools", timeout.Token);
            var surface = window.FindControl<ImageSurface>("PreviewSurface")!;
            model.Transcript[0].OpenImage(1);
            window.UpdateLayout();
            Assert.NotNull(model.PreviewImage);
            Assert.True(surface.IsEffectivelyVisible);
            Assert.False(ToolPane(window).IsEffectivelyVisible);

            Click(window, Examine(window));
            Assert.Null(model.PreviewImage);
            Assert.False(surface.IsEffectivelyVisible);
            Assert.True(ToolPane(window).IsEffectivelyVisible);
            Assert.Equal(2, model.PreviewTabs.Count);

            model.ActivatePreviewTab(model.PreviewTabs[0]);
            window.UpdateLayout();
            Assert.NotNull(model.PreviewImage);
            Assert.True(surface.IsEffectivelyVisible);
            Assert.False(ToolPane(window).IsEffectivelyVisible);

            model.ActivatePreviewTab(model.PreviewTabs[1]);
            window.UpdateLayout();
            Assert.Null(model.PreviewImage);
            Assert.True(ToolPane(window).IsEffectivelyVisible);
            Assert.Equal(3, Texts(ToolPane(window), "Tool call").Count);

            // Closing the tool tab hands the pane back to the image.
            model.ClosePreviewTab(model.PreviewTabs[1]);
            window.UpdateLayout();
            Assert.NotNull(model.PreviewImage);
            Assert.False(ToolPane(window).IsEffectivelyVisible);
        }
        finally
        {
            timeout.Cancel();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ToolTabShowsOnlyToolControls()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var agent = new Session();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", timeout.Token);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await OpenChatAsync(window, model, "Tools", timeout.Token);
            var pane = window.FindControl<Grid>("PreviewPane")!;
            model.Transcript[0].OpenImage(1);
            window.UpdateLayout();
            Assert.Single(Buttons(pane, "Open externally"));
            Assert.Single(Buttons(pane, "Close image tab"));
            Assert.Empty(Buttons(pane, "Close tool tab"));

            Click(window, Examine(window));
            Assert.Empty(Buttons(pane, "Open externally"));
            Assert.Empty(Buttons(pane, "Close image tab"));
            Click(window, Assert.Single(Buttons(pane, "Close tool tab")));
            var image = Assert.Single(model.PreviewTabs);
            Assert.True(image.Active);
            Assert.Single(Buttons(pane, "Open externally"));
            Assert.Single(Buttons(pane, "Close image tab"));
        }
        finally
        {
            timeout.Cancel();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ToolPreviewStaysWithItsChat()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var agent = new Session();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", timeout.Token);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await OpenChatAsync(window, model, "Tools", timeout.Token);
            Click(window, Examine(window));
            Assert.True(ToolPane(window).IsEffectivelyVisible);

            await OpenChatAsync(window, model, "Other", timeout.Token);
            Assert.Empty(model.PreviewTabs);
            Assert.False(ToolPane(window).IsEffectivelyVisible);

            await OpenChatAsync(window, model, "Tools", timeout.Token);
            var tab = Assert.Single(model.PreviewTabs, t => t.Name.Contains("tool", StringComparison.OrdinalIgnoreCase));
            model.ActivatePreviewTab(tab);
            window.UpdateLayout();
            Assert.True(ToolPane(window).IsEffectivelyVisible);
            Assert.Equal(["1. Read · 3 lines", "2. Read · 9 lines", "3. Edit · Completed"], Texts(ToolPane(window), "Tool call"));
            Assert.False(model.Transcript.Display[1].Expanded);
        }
        finally
        {
            timeout.Cancel();
            window.Close();
        }
    }

    private static Button Examine(MainWindow window) =>
        Assert.Single(VisibleHistory(window).GetVisualDescendants().OfType<Button>(),
            b => AutomationProperties.GetName(b) == "Examine in preview");

    private static Control ToolPane(MainWindow window) =>
        Assert.IsAssignableFrom<Control>(window.FindControl<Control>("ToolPreview"));

    private static List<string> Texts(Control root, string name) =>
        root.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => AutomationProperties.GetName(t) == name && t.IsEffectivelyVisible)
            .OrderBy(t => t.TranslatePoint(default, root)?.Y ?? 0)
            .Select(t => t.Inlines is { Count: > 0 } runs
                ? string.Concat(runs.OfType<Avalonia.Controls.Documents.Run>().Select(run => run.Text))
                : t.Text ?? "").ToList();

    private static List<Button> Buttons(Control root, string name) =>
        root.GetVisualDescendants().OfType<Button>()
            .Where(b => AutomationProperties.GetName(b) == name && b.IsEffectivelyVisible)
            .OrderBy(b => b.TranslatePoint(default, root)?.Y ?? 0).ToList();

    private static HistoryView VisibleHistory(MainWindow window) =>
        Assert.Single(window.GetVisualDescendants().OfType<HistoryView>(), view => view.IsEffectivelyVisible);

    private static async Task WaitAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition())
        {
            token.ThrowIfCancellationRequested();
            await Task.Delay(10, token);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static async Task OpenChatAsync(MainWindow window, WorkspaceViewModel model, string title, CancellationToken token)
    {
        window.UpdateLayout();
        Click(window, Assert.Single(window.GetVisualDescendants().OfType<Button>(),
            b => b.Content is TextBlock text && text.Text == title));
        Assert.Equal(title, model.Selected?.Title);
        await model.HistoryLoaded.WaitAsync(token);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void Click(MainWindow window, Control control)
    {
        Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0, $"{control} must be arranged.");
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)
                    ?? throw new InvalidOperationException("Detached control.");
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private sealed class Session : IAgentSession, ITurnSession, IToolDetailSession
    {
        public string? PinnedConversation => "tools";
        public List<string> Requested { get; } = new();

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("tools", "Tools", "", ""), new("other", "Other", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new(false, id == "tools"
                ? [
                    new() { Id = "ask", Role = "user", ContentJson = ImageContent() },
                    Tool("ta", "ua", "read: 3 lines"),
                    Tool("tb", "ub", "read: 9 lines"),
                    Tool("tc", "uc", "edit: Completed"),
                    new() { Id = "done", Role = "assistant", Content = "Done." }
                ]
                : [new() { Id = "other-turn", Role = "assistant", Content = "Other history" }]);
        }

        private static Wire.PersistedTurn Tool(string id, string use, string content) => new()
        {
            Id = id, Role = "tool", Content = content,
            ContentJson = $$$"""[{"type":"tool_use","id":"{{{use}}}","name":"read","input":{"path":"x"}}]"""
        };

        private static string ImageContent()
        {
            using var bitmap = new SKBitmap(8, 6);
            bitmap.Erase(SKColors.Red);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return JsonSerializer.Serialize<object[]>([
                new { type = "text", text = "Look" },
                new { type = "image", media_type = "image/png", image_data = Convert.ToBase64String(png.ToArray()) }
            ]);
        }

        public Task<ToolCallDetail?> ReadToolCallAsync(string chat, string toolUseId, CancellationToken token)
        {
            Requested.Add(toolUseId);
            var result = string.Join('\n', Enumerable.Range(1, 40).Select(i => $"line {i}"));
            return Task.FromResult<ToolCallDetail?>(new("read", """{"path":"b.txt"}""", result, false, 0));
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();

        public async IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public void Dispose() { }
    }
}
