using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Grpc.Core;
using SkiaSharp;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.WindowTests;

// Phase 6 visual check for the named-project sidebar: light and dark themes at normal width,
// narrow width and increased zoom. Headless only, synthetic chats and projects, temporary
// appearance/navigation files. Writes bin/visual/projects/*.png plus a contact sheet; opt-in
// through CERCANO_CAPTURE_VISUALS=1, like VisualCaptureTests.
public sealed class ProjectVisualTests
{
    private static readonly (string Name, double Width, double Height, int ZoomSteps)[] Layouts =
    [
        ("normal", 1440, 860, 0),
        ("narrow", 800, 650, 0),
        ("zoom130", 1440, 860, 3),
    ];

    private static string VisualOutput => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "visual", "projects"));

    private static RawInputModifiers Primary => OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

    public static bool CaptureEnabled => VisualCaptureTests.CaptureEnabled;

    [AvaloniaFact(Skip = "Set CERCANO_CAPTURE_VISUALS=1 to write headless capture PNGs.", SkipUnless = nameof(CaptureEnabled))]
    public async Task CaptureProjectSidebarThemesWidthsAndZoom()
    {
        var output = Directory.CreateDirectory(VisualOutput).FullName;
        var isolation = Directory.CreateTempSubdirectory("cercano-project-visual-");
        var captures = new List<(string Label, string Path)>();
        try
        {
            var preferences = Path.Combine(isolation.FullName, "appearance.json");
            var themes = new CustomThemes(isolation.CreateSubdirectory("themes").FullName);
            foreach (var daylight in new[] { true, false })
            foreach (var (name, width, height, zoom) in Layouts)
            {
                var navigation = new ChatNavigation(Path.Combine(isolation.FullName, $"navigation-{daylight}-{name}.json"));
                var model = new WorkspaceViewModel { LateTitleDelays = [] };
                await model.ConfigureNavigationAsync("fixture", navigation);
                await model.LoadAsync(new Session(), "fixture", CancellationToken.None);
                await model.HistoryLoaded;
                await model.RefreshProjectsAsync();
                var window = new MainWindow { Width = width, Height = height, DataContext = model };
                try
                {
                    window.LoadAppearance(preferences, daylight: daylight, customThemes: themes);
                    window.Show();
                    Settle(window);
                    for (var i = 0; i < zoom; i++) Press(window, PhysicalKey.Equal, Primary);
                    var scale = 1 + zoom / 10d;
                    Assert.Equal(scale, Get(window, "MainSurface").TransformToVisual(window)!.Value.M11, 6);

                    // Narrow and zoomed layouts collapse the sidebar automatically; show it by hand.
                    var pane = Get(window, "ProjectsPane");
                    if (!pane.IsVisible) Click(window, Get(window, "ProjectsToggle"));
                    Assert.True(pane.IsEffectivelyVisible, $"{name}: sidebar hidden");

                    // Open Alpha so filed chats and the project hierarchy are both in frame.
                    Click(window, Header(window, "Expand Alpha"));
                    Assert.Equal(["Collapse Alpha", "Expand Beta", "Expand Empty", "Expand Unfiled"], Headers(window).Select(Name));

                    var client = new Rect(window.ClientSize);
                    Assert.Equal(new Size(width, height), window.ClientSize);
                    var paneBounds = On(window, pane);
                    Assert.True(client.Inflate(1).Contains(paneBounds), $"{name}: pane {paneBounds} outside {client}");
                    Assert.True(paneBounds.Width >= PaneLayout.ProjectsMinimum * scale - 1, $"{name}: pane width {paneBounds.Width}");
                    var list = Get(window, "ChatList");
                    Assert.True(On(window, list).Height > 120, $"{name}: chat list {On(window, list)}");
                    AssertHit(window, Get(window, "ChatSearch"));
                    AssertHit(window, Get(window, "ProjectsToggle"));
                    foreach (var header in Headers(window))
                    {
                        var bounds = On(window, header);
                        Assert.True(bounds.X >= paneBounds.X - 1 && bounds.Right <= paneBounds.Right + 1, $"{name}: {Name(header)} {bounds} outside {paneBounds}");
                        Assert.True(bounds.Height >= 20 * scale - 1, $"{name}: {Name(header)} height {bounds.Height}");
                    }
                    var titles = ChatTitleBlocks(window);
                    Assert.Contains(titles, t => t.Text == "Synthetic sidebar polish");
                    Assert.Contains(titles, t => t.Text == "Synthetic undo walkthrough");
                    foreach (var title in titles)
                    {
                        var bounds = On(window, title);
                        Assert.True(bounds.Width > 0 && bounds.X >= paneBounds.X - 1 && bounds.Right <= paneBounds.Right + 1,
                            $"{name}: title '{title.Text}' {bounds} outside {paneBounds}");
                    }
                    Assert.True(On(window, Get(window, "ChatPane")).Right <= width + 1);

                    var file = Path.Combine(output, $"projects-{(daylight ? "light" : "dark")}-{name}.png");
                    window.UpdateLayout();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    using (var frame = window.CaptureRenderedFrame())
                    {
                        Assert.NotNull(frame);
                        Assert.Equal(new PixelSize((int)width, (int)height), frame.PixelSize);
                        frame.Save(file, PngBitmapEncoderOptions.Default);
                    }
                    captures.Add(($"{(daylight ? "light" : "dark")} {name} {width}x{height} @{scale:0%}", file));
                }
                finally { window.Close(); }
            }
            WriteContactSheet(captures, Path.Combine(output, "projects-contact-sheet.png"));
        }
        finally { isolation.Delete(recursive: true); }
    }

    // Two rows (light, dark) of three cells (normal, narrow, zoom); each cell is scaled to 480
    // wide and labeled so the parent can review all six states in one image.
    private static void WriteContactSheet(List<(string Label, string Path)> captures, string path)
    {
        const int cellWidth = 480, cellHeight = 330, label = 22, pad = 8, columns = 3;
        var rows = (captures.Count + columns - 1) / columns;
        using var sheet = new SKBitmap(columns * (cellWidth + pad) + pad, rows * (cellHeight + label + pad) + pad);
        using var canvas = new SKCanvas(sheet);
        canvas.Clear(new SKColor(0x80, 0x80, 0x80));
        using var font = new SKFont(SKTypeface.Default, 14);
        using var ink = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        for (var i = 0; i < captures.Count; i++)
        {
            using var image = SKBitmap.Decode(captures[i].Path);
            Assert.NotNull(image);
            var x = pad + i % columns * (cellWidth + pad);
            var y = pad + i / columns * (cellHeight + label + pad);
            canvas.DrawText(captures[i].Label, x + 2, y + 16, font, ink);
            var fit = Math.Min((float)cellWidth / image.Width, (float)cellHeight / image.Height);
            var target = SKRect.Create(x, y + label, image.Width * fit, image.Height * fit);
            using var image2 = SKImage.FromBitmap(image);
            canvas.DrawImage(image2, target, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }
        canvas.Flush();
        using var png = sheet.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.Create(path);
        png.SaveTo(stream);
    }

    private static Control Get(Window window, string name) => Assert.IsAssignableFrom<Control>(window.FindControl<Control>(name));

    private static Rect On(Window window, Visual control) =>
        new Rect(control.Bounds.Size).TransformToAABB(control.TransformToVisual(window)!.Value);

    private static string? Name(Button b) => AutomationProperties.GetName(b);

    private static Button[] Headers(Window window) =>
        window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && b.DataContext is SidebarEntry { FoldableHeader: true, ArchiveHeader: false })
            .ToArray();

    private static Button Header(Window window, string name) => Headers(window).Single(b => Name(b) == name);

    private static TextBlock[] ChatTitleBlocks(Window window) =>
        window.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && t.Classes.Contains("chat-title")).ToArray();

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(); // Hit testing reads the rendered scene.
    }

    private static void Press(Window window, PhysicalKey key, RawInputModifiers modifiers)
    {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
        Settle(window);
    }

    private static void AssertHit(Window window, Control control)
    {
        var bounds = On(window, control);
        Assert.True(new Rect(window.ClientSize).Inflate(1).Contains(bounds), $"{control.Name} {bounds} outside {window.ClientSize}");
        var hit = window.InputHitTest(bounds.Center) as Visual;
        Assert.True(hit != null && (hit == control || control.IsVisualAncestorOf(hit)), $"{control.Name} at {bounds}: hit {hit}");
    }

    private static void Click(Window window, Control control)
    {
        AssertHit(window, control);
        var center = On(window, control).Center;
        window.MouseMove(center);
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        window.MouseMove(new Point(0, 0));
        Settle(window);
    }

    // Synthetic projects and chats only; no paths outside /synthetic, no real history.
    private sealed class Session : IAgentSession, IProjectSession
    {
        // Relative to now: the sidebar pages out chats older than its recent-activity cutoff.
        private static readonly DateTimeOffset Stamp = DateTimeOffset.UtcNow;

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(
            [
                new("a1", "Synthetic sidebar polish", "/synthetic/repo-a", "", Stamp),
                new("a2", "Synthetic undo walkthrough", "/synthetic/repo-b", "", Stamp.AddMinutes(-5)),
                new("a3", "A deliberately long synthetic chat title that must ellipsize in the sidebar", "/synthetic/repo-a", "", Stamp.AddMinutes(-9)),
                new("b1", "Synthetic routing notes", "/synthetic/repo-c", "", Stamp.AddMinutes(-20)),
                new("u1", "Synthetic unfiled chat", "/synthetic/repo-c", "", Stamp.AddMinutes(-30)),
                new("u2", "Another synthetic unfiled chat", "/synthetic/repo-a", "", Stamp.AddMinutes(-40)),
            ]);

        public Task<Wire.ProjectSnapshot> GetProjectSnapshotAsync(CancellationToken token) =>
            Task.FromResult(new Wire.ProjectSnapshot
            {
                Revision = 7,
                Projects =
                {
                    new Wire.ProjectSummary { Id = "p-alpha", Name = "Alpha", MemberCount = 3 },
                    new Wire.ProjectSummary { Id = "p-beta", Name = "Beta", MemberCount = 1 },
                    new Wire.ProjectSummary { Id = "p-empty", Name = "Empty", DefaultDir = "/synthetic/empty" },
                },
                Memberships =
                {
                    new Wire.ProjectMembership { ConversationId = "a1", ProjectId = "p-alpha" },
                    new Wire.ProjectMembership { ConversationId = "a2", ProjectId = "p-alpha" },
                    new Wire.ProjectMembership { ConversationId = "a3", ProjectId = "p-alpha" },
                    new Wire.ProjectMembership { ConversationId = "b1", ProjectId = "p-beta" },
                },
            });

        public Task<Wire.ProjectMutationResponse> MutateProjectsAsync(Wire.ProjectMutationRequest request, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<Wire.ProjectMutationResponse> UndoProjectActionAsync(Wire.UndoProjectActionRequest request, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<Wire.CreateProjectChatResponse> CreateProjectChatAsync(Wire.CreateProjectChatRequest request, CancellationToken token) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
