using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using SkiaSharp;
using System.Text.Json;
using Xunit;
using NavIcon = Avalonia.Controls.Shapes.Path;

namespace Cercano.Desktop.WindowTests;

public class VisualCaptureTests
{
    private static readonly (string Label, string FileStem)[] Pages =
    [
        ("General", "general"),
        ("Cloud accounts", "cloud-accounts"),
        ("Routing", "routing"),
        ("Runtime", "runtime"),
        ("Local models", "local-models"),
        ("MCP", "mcp"),
        ("Appearance", "appearance"),
        ("Token metrics", "token-metrics"),
        ("Context", "context")
    ];

    public static bool CaptureEnabled => Environment.GetEnvironmentVariable("CERCANO_CAPTURE_VISUALS") == "1";

    // Test binaries run from bin/<configuration>/<framework>; every capture lands in
    // bin/visual, which compare_visuals.py reads and where it writes comparison.html.
    private static string VisualOutput => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "visual"));

    // Shown by a production Settings page only when it has no usable agent session.
    private static readonly string[] DisconnectedText =
    [
        "Connect to an agent", "Not connected", "Sign-in is unavailable", "Refresh to load", "Runtime unavailable.",
        "Routing unavailable", "Local models unavailable.", "Model tiers unavailable.", "unavailable on this connection",
        "Could not load", "Could not read",
    ];

    // Disconnected-state captures. These are kept apart from the design comparison: the study
    // pages render example data, so settings-disconnected/*.png is only a reference for the
    // empty-session state and is never diffed against docs/features/desktop/settings.
    [AvaloniaFact(Skip = "Set CERCANO_CAPTURE_VISUALS=1 to write headless capture PNGs.", SkipUnless = nameof(CaptureEnabled))]
    public void CaptureWorkspaceAndSettings()
    {
        var output = VisualOutput;
        var settingsOutput = Directory.CreateDirectory(Path.Combine(output, "settings-disconnected")).FullName;
        var isolation = Directory.CreateTempSubdirectory("cercano-visual-");
        try
        {
            var preferences = Path.Combine(isolation.FullName, "appearance.json");
            var themes = new CustomThemes(isolation.CreateSubdirectory("themes").FullName);
            foreach (var daylight in new[] { false, true })
            {
                // No desktop lifetime or agent session is started by this test.
                var window = new MainWindow { Width = 1440, Height = 860, DataContext = new WorkspaceViewModel() };
                try
                {
                    window.LoadAppearance(preferences, daylight: daylight, customThemes: themes);
                    window.Show();
                    Assert.True(Named<Grid>(window, "WorkspaceGrid").IsEffectivelyVisible);
                    Save(window, Path.Combine(output, daylight ? "daylight.png" : "workspace.png"));

                    Click(window, Named<Button>(window, "SettingsButton"));
                    var menu = Named<StackPanel>(window, "SettingsMenu");
                    var title = Named<TextBlock>(window, "SettingsTitle");
                    var back = Named<Button>(window, "BackButton");
                    var pageHost = Named<Grid>(window, "PageHost");
                    Assert.True(title.IsEffectivelyVisible);
                    Assert.Same(title.Parent, back.Parent!.Parent); // Back sits in the title bar action group.
                    Assert.Equal(new[] { "WORKSPACE", "INFERENCE", "INTEGRATIONS", "INTERFACE", "INSPECTION" },
                        menu.Children.OfType<TextBlock>().Select(group => group.Text));
                    var buttons = menu.Children.OfType<Button>().ToArray();
                    Assert.Equal(Pages.Select(page => page.Label), buttons.Select(button => Assert.IsType<string>(button.Content)));
                    var suffix = daylight ? "-daylight.png" : ".png";
                    foreach (var (label, fileStem) in Pages)
                    {
                        var item = Assert.Single(buttons, b => Equals(b.Content, label));
                        Click(window, item);
                        Assert.Equal($"Settings  /  {label}", title.Text);
                        Assert.Same(item, Assert.Single(buttons, b => b.Classes.Contains("active")));
                        Assert.Equal(Color.Parse(daylight ? "#E6D7B0" : "#393939"),
                            Assert.IsAssignableFrom<ISolidColorBrush>(item.Background).Color);
                        var icon = Assert.Single(item.GetVisualDescendants().OfType<NavIcon>());
                        Assert.NotNull(icon.Data);
                        Assert.Equal(Color.Parse(daylight ? "#7A4E0A" : "#FFB84D"),
                            Assert.IsAssignableFrom<ISolidColorBrush>(icon.Stroke).Color);
                        Assert.Single(pageHost.Children, page => page.IsEffectivelyVisible);
                        Save(window, Path.Combine(settingsOutput, fileStem + suffix));
                    }
                    Click(window, back);
                    Assert.False(title.IsEffectivelyVisible);
                    Assert.False(back.IsEffectivelyVisible);
                    Assert.True(Named<Grid>(window, "WorkspaceGrid").IsEffectivelyVisible);
                }
                finally { window.Close(); }
            }
        }
        finally { isolation.Delete(recursive: true); }
    }

    // Populated captures for the design comparison: the production MainWindow and Settings
    // pages, driven by the deterministic SettingsFixtureSession, written to settings/*.png.
    [AvaloniaFact(Skip = "Set CERCANO_CAPTURE_VISUALS=1 to write headless capture PNGs.", SkipUnless = nameof(CaptureEnabled))]
    public async Task CapturePopulatedSettings()
    {
        var settingsOutput = Directory.CreateDirectory(Path.Combine(VisualOutput, "settings")).FullName;
        var isolation = Directory.CreateTempSubdirectory("cercano-visual-");
        try
        {
            var preferences = Path.Combine(isolation.FullName, "appearance.json");
            var themes = new CustomThemes(isolation.CreateSubdirectory("themes").FullName);
            foreach (var daylight in new[] { false, true })
            {
                var model = new WorkspaceViewModel();
                var window = new MainWindow { Width = 1440, Height = 860, DataContext = model };
                try
                {
                    window.LoadAppearance(preferences, daylight: daylight, customThemes: themes);
                    window.Show();
                    await model.LoadAsync(new SettingsFixtureSession(), "localhost:50051", CancellationToken.None);
                    await model.HistoryLoaded;
                    model.Selected = SettingsFixtureSession.Chats[0];
                    await model.HistoryLoaded;
                    await Settle(window);

                    Click(window, Named<Button>(window, "SettingsButton"));
                    var menu = Named<StackPanel>(window, "SettingsMenu");
                    var title = Named<TextBlock>(window, "SettingsTitle");
                    var pageHost = Named<Grid>(window, "PageHost");
                    var buttons = menu.Children.OfType<Button>().ToArray();
                    Assert.Equal(Pages.Select(page => page.Label), buttons.Select(button => Assert.IsType<string>(button.Content)));
                    var suffix = daylight ? "-daylight.png" : ".png";
                    foreach (var (label, fileStem) in Pages)
                    {
                        Click(window, Assert.Single(buttons, b => Equals(b.Content, label)));
                        await Settle(window);
                        Assert.Equal($"Settings  /  {label}", title.Text);
                        var page = Assert.Single(pageHost.Children, child => child.IsEffectivelyVisible);
                        var shown = page.GetVisualDescendants().OfType<TextBlock>()
                            .Where(text => text.IsEffectivelyVisible && !string.IsNullOrEmpty(text.Text))
                            .Select(text => text.Text!).ToArray();
                        var disconnected = shown.Where(text => DisconnectedText.Any(text.Contains)).ToArray();
                        Assert.True(disconnected.Length == 0,
                            $"{label} rendered a disconnected state: {string.Join(" | ", disconnected)}");
                        Save(window, Path.Combine(settingsOutput, fileStem + suffix));
                        // Visible text beside each capture, for reviewing the populated state.
                        File.WriteAllLines(Path.Combine(settingsOutput, fileStem + suffix.Replace(".png", ".txt")), shown);
                    }
                }
                finally { window.Close(); }
            }
        }
        finally { isolation.Delete(recursive: true); }
    }

    // Lets the page's fixture reads complete; every fixture call returns synchronously
    // completed tasks, so a bounded number of dispatcher passes is deterministic.
    private static async Task Settle(MainWindow window)
    {
        for (var i = 0; i < 20; i++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        window.UpdateLayout();
    }

    private static T Named<T>(MainWindow window, string name) where T : Control =>
        Assert.IsType<T>(window.FindControl<T>(name));

    // Apples-to-apples capture for the design pass: the study references render
    // fixture chats, pins, recents and a transcript, so the comparison VM loads
    // the same shape of data instead of an empty workspace.
    [AvaloniaFact(Skip = "Set CERCANO_CAPTURE_VISUALS=1.", SkipUnless = nameof(CaptureEnabled))]
    public async Task CaptureWorkspaceWithStudyShapedChats()
    {
        var output = VisualOutput;
        Directory.CreateDirectory(output);
        var isolation = new DirectoryInfo(Path.Combine(Path.GetTempPath(), $"cercano-capture-{Guid.NewGuid():N}"));
        isolation.Create();
        var preferences = Path.Combine(isolation.FullName, "appearance.json");
        var themes = new CustomThemes(isolation.CreateSubdirectory("themes").FullName);
        var navigationPath = Path.Combine(isolation.FullName, "navigation.json");
        var navigation = new ChatNavigation(navigationPath);
        var chats = new[]
        {
            new ChatSummary("c1", "Desktop workspace", "Cercano",
                "Checked the layout against the TUI. Colors, spacing and export match; shortcuts are wired for native keys."),
            new ChatSummary("c2", "Attachment lifecycle", "Cercano",
                "Restore screenshots by attachment ID when resuming."),
            new ChatSummary("c3", "Keyboard shortcuts", "Cercano", ""),
            new ChatSummary("c4", "Model routing", "Cercano",
                "Review the primary, secondary, and local model routes."),
            new ChatSummary("c5", "Image input guide", "Developer docs",
                "Document supported image formats and paste behavior."),
            new ChatSummary("c6", "CLI reference", "Developer docs", "Update the command reference."),
        };
        navigation.SetPinned("capture", "c1", true);
        navigation.SetPinned("capture", "c6", true);
        foreach (var id in new[] { "c2", "c5", "c4" }) navigation.RecordExplicitOpen("capture", id);
        var session = new StudySession(chats);
        foreach (var daylight in new[] { false, true })
        {
            var model = new WorkspaceViewModel();
            await model.ConfigureNavigationAsync("capture", navigation);
            var window = new MainWindow { Width = 1440, Height = 860, DataContext = model };
            try
            {
                window.LoadAppearance(preferences, daylight: daylight, customThemes: themes);
                window.Show();
                await model.LoadAsync(session, "capture", CancellationToken.None);
                await model.HistoryLoaded;
                model.Selected = chats[0];
                await model.HistoryLoaded;
                Save(window, Path.Combine(output, daylight ? "fixture-daylight.png" : "fixture-workspace.png"));

                // Open both attached images in the preview pane and let the fixture
                // task feed render its tab, then capture the interactive state.
                var rows = model.Transcript;
                var imageRows = Enumerable.Range(0, rows.Count).Select(i => rows[i])
                    .Where(r => r.Blocks is { Count: > 1 } && r.Blocks.Any(b => b.Data != null)).ToList();
                imageRows[0].OpenImage(1);
                imageRows[^1].OpenImage(1);
                for (var i = 0; i < 200 && model.TaskTabs.Length == 0; i++)
                {
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    await Task.Delay(20);
                }
                Assert.Single(model.TaskTabs);
                window.UpdateLayout();
                Save(window, Path.Combine(output, daylight ? "fixture-preview-daylight.png" : "fixture-preview.png"));
            }
            finally { window.Close(); }
        }
        isolation.Delete(recursive: true);
    }

    private sealed class StudySession(ChatSummary[] chats) : IAgentSession, ITurnSession, ITaskFeed,
        IUsageSession, IRoutingSession, IGeneralConfigSession
    {
        public string? PinnedConversation => "c1";
        public bool IsPinned => false;

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(chats);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            if (id != "c1") yield break;
            yield return new HistoryPage(false,
            [
                new Agent.PersistedTurn { Id = "t1", Role = "user",
                    Content = "Check the desktop layout against this TUI and export a screenshot." },
                new Agent.PersistedTurn { Id = "t2", Role = "assistant",
                    Content = "# Layout check\n\nThe colors match. I'll check the keyboard shortcuts and export the preview.\n\n" +
                              "- Colors verified\n- Shortcuts wired\n\nRun `cercano --render` to compare." },
                new Agent.PersistedTurn { Id = "t3", Role = "user",
                    Content = "Attach the hero image.", ContentJson = ImageContent(0xE4, 0x82, 0x12, "Image 1") },
                new Agent.PersistedTurn { Id = "t4", Role = "assistant",
                    Content = "**Done.** The preview exported to `exports/desktop.png`." },
                new Agent.PersistedTurn { Id = "t5", Role = "user",
                    Content = "Attach the accent image.", ContentJson = ImageContent(0x2E, 0xA8, 0xBC, "Image 2") },
                new Agent.PersistedTurn { Id = "t6", Role = "assistant",
                    Content = "Both images are attached." },
            ]);
        }

        public async IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new Agent.TaskSubscriptionEvent
            {
                Task = new Agent.TaskLifecycleSnapshot
                {
                    TaskId = "task-1", ChildId = "child-1", ParentId = "c1",
                    Status = "running", Task = "Review the layout"
                }
            };
            yield return new Agent.TaskSubscriptionEvent { SnapshotComplete = true };
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();

        // Footer fixture data: usage 27.8k / 131k, one cloud profile on the
        // primary chip, an everyday open model on the local chip.
        public Task<Agent.GetContextUsageResponse> ReadContextUsageAsync(string id, CancellationToken token) =>
            Task.FromResult(new Agent.GetContextUsageResponse
            {
                TokensUsed = 27800, ModelMax = 131072, Percent = 21.2,
                RawTokens = 41200, MessageTokens = 27800
            });

        public Task<Agent.GetTokenMetricsResponse> ReadTokenMetricsAsync(string preset, CancellationToken token) =>
            Task.FromResult(new Agent.GetTokenMetricsResponse());

        public Task<Agent.RoutingSnapshot> ReadRoutesAsync(CancellationToken token) =>
            Task.FromResult(new Agent.RoutingSnapshot
            {
                Assignments = new Agent.RoutingAssignments { Primary = "work" },
                Profiles = { new Agent.CloudProfileInfo
                {
                    Name = "work",
                    EffectiveQualityModels = { { "premium", "gpt-6-astra" }, { "standard", "gpt-6-astra" } }
                } }
            });

        public Task<string> SaveRoutesAsync(Agent.RoutingAssignments expected, Agent.RoutingAssignments draft,
            CancellationToken token) => throw new NotSupportedException();

        public Task<Agent.GetConfigResponse> ReadGeneralConfigAsync(CancellationToken token) =>
            Task.FromResult(new Agent.GetConfigResponse { OpenModel = "qwen3:8b", OpenRuntime = "llama_server" });

        public Task<Agent.UpdateConfigResponse> UpdateGeneralConfigAsync(Agent.UpdateConfigRequest patch,
            CancellationToken token) => throw new NotSupportedException();

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) =>
            throw new NotSupportedException();

        public void Dispose() { }

        // Text / inline PNG / text with base64 image data, as SavedBlocks reads it.
        private static string ImageContent(byte r, byte g, byte b, string label)
        {
            using var bitmap = new SKBitmap(640, 320);
            bitmap.Erase(new SKColor(r, g, b));
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return JsonSerializer.Serialize<object[]>([
                new { type = "text", text = label },
                new { type = "image", media_type = "image/png", image_data = Convert.ToBase64String(png.ToArray()) }
            ]);
        }
    }


    private static void Click(MainWindow window, Button button)
    {
        window.UpdateLayout();
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
        Assert.True(button.Bounds.Width > 0 && button.Bounds.Height > 0);
        var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
        Assert.True(center.HasValue);
        window.MouseMove(center.Value);
        window.MouseDown(center.Value, MouseButton.Left);
        window.MouseUp(center.Value, MouseButton.Left);
        window.MouseMove(new Point(0, 0));
        window.UpdateLayout();
    }

    internal static void Save(MainWindow window, string path)
    {
        window.UpdateLayout();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        Assert.Equal(new PixelSize(1440, 860), frame.PixelSize);
        frame.Save(path, PngBitmapEncoderOptions.Default);
    }
}
