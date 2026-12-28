using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

/// <summary>
/// Approved design B (docs/features/desktop/transcript/sidebar-options.png, middle panel):
/// a rounded inset charcoal selected fill with a 3 DIP orange rail, a bold bright selected
/// title, muted inactive titles, an orange RECAP label and a chat
/// action strip that is collapsed on all rows until hover or keyboard focus.
/// Every check reads effective properties or rendered pixels from a real headless window.
/// </summary>
public sealed class SidebarRowStyleWindowTests(ITestOutputHelper output)
{
    private const string Selected = "Traffic Lab";
    private const string Inactive = "General";

    [AvaloniaFact]
    public async Task SelectedAndInactiveRowsRenderTheApprovedStyle()
    {
        await using var fixture = await Fixture.StartAsync();
        var window = fixture.Window;
        Park(window);
        Probe(window);

        var selectedRow = Row(window, Selected);
        var inactiveRow = Row(window, Inactive);
        var selectedTitle = Title(window, Selected);
        var inactiveTitle = Title(window, Inactive);

        // Original case, bold bright selected title and muted others.
        AssertSidebarFont(selectedTitle, nonMacSize: 13.5);
        AssertSidebarFont(inactiveTitle, nonMacSize: 13.5);
        Assert.Equal(Selected, selectedTitle.Text);
        Assert.Equal(Inactive, inactiveTitle.Text);
        Assert.True(selectedTitle.FontWeight >= FontWeight.SemiBold, $"selected weight {selectedTitle.FontWeight}");
        Assert.True(inactiveTitle.FontWeight <= FontWeight.Normal, $"inactive weight {inactiveTitle.FontWeight}");
        Assert.Equal(Color(window, "Strong"), SolidColor(selectedTitle.Foreground));
        Assert.Equal(Color(window, "Chat"), SolidColor(inactiveTitle.Foreground));

        // Rounded, inset charcoal fill on the selected row only.
        Assert.Equal(Avalonia.Media.Color.Parse("#303439"), SolidColor(selectedRow.Background));
        Assert.Equal(Color(window, "SidebarSelected"), SolidColor(selectedRow.Background));
        Assert.True(inactiveRow.Background is null || SolidColor(inactiveRow.Background).A == 0);
        Assert.True(selectedRow.CornerRadius.TopLeft >= 4);
        var pane = InWindow(window, Named<Grid>(window, "ProjectsPane"));
        var rowBox = InWindow(window, selectedRow);
        Assert.InRange(rowBox.Left - pane.Left, 4, 14);
        Assert.InRange(pane.Right - rowBox.Right, 4, 20);

        // A 3 DIP inset orange left rail on the selected row only.
        var rail = Rail(selectedRow);
        Assert.True(rail.IsEffectivelyVisible);
        Assert.Equal(3, rail.Bounds.Width, 1);
        Assert.Equal(Color(window, "Orange"), SolidColor(rail.Background));
        Assert.True(rail.Bounds.Height < selectedRow.Bounds.Height, "rail must be inset vertically");
        Assert.False(Rail(inactiveRow).IsEffectivelyVisible);

        // Compact but comfortable rows.
        var pitch = InWindow(window, Title(window, "Motile Unit Routing")).Top - InWindow(window, inactiveTitle).Top;
        Assert.InRange(pitch, 26, 34);
        if (OperatingSystem.IsMacOS())
            Assert.Equal(28, pitch);

        // Project names retain their emphasis; recap typography follows the app default.
        var project = Assert.Single(Visible<TextBlock>(window), t => t.Classes.Contains("project-name") && t.Text == "traffic-lab");
        AssertSidebarFont(project, nonMacSize: 13);
        if (OperatingSystem.IsMacOS())
            Assert.Equal(13, project.Bounds.Height);
        Assert.Equal(FontWeight.SemiBold, project.FontWeight);
        Assert.Equal(Color(window, "Gold"), SolidColor(project.Foreground));
        var recapTitle = Named<TextBlock>(window, "SidebarRecapTitle");
        AssertRecapFont(recapTitle);
        var recapLabel = Assert.Single(Named<Border>(window, "SidebarRecap").GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "RECAP");
        Assert.Equal(Color(window, "Orange"), SolidColor(recapLabel.Foreground));
        AssertRecapFont(recapLabel);
        var recapBody = Named<TextBlock>(window, "SidebarRecapText");
        AssertRecapFont(recapBody);
        Assert.Equal(13, recapBody.FontSize);
        Assert.Equal(19, recapBody.LineHeight);

        // Rendered pixels: rail orange, selected fill charcoal, inactive row shows sidebar color.
        using var frame = window.CaptureRenderedFrame()!;
        var pixels = Pixels(frame);
        var railBox = InWindow(window, rail);
        Assert.Equal(Color(window, "Orange"), pixels.At(railBox.Center));
        Assert.Equal(Avalonia.Media.Color.Parse("#303439"), pixels.At(new Point(rowBox.Right - 3, rowBox.Center.Y)));
        var inactiveBox = InWindow(window, inactiveRow);
        Assert.Equal(Color(window, "Sidebar"), pixels.At(new Point(inactiveBox.Right - 3, inactiveBox.Center.Y)));
        Assert.Equal(Color(window, "Sidebar"), pixels.At(new Point(inactiveBox.Left + 1.5, inactiveBox.Center.Y)));
    }

    [AvaloniaTheory]
    [InlineData(Selected)]
    [InlineData(Inactive)]
    public async Task HoverTradesTitleWidthForBothActionsWithoutMovingTheRow(string name)
    {
        await using var fixture = await Fixture.StartAsync();
        var window = fixture.Window;
        Park(window);
        var title = Title(window, name);
        var row = Row(window, name);
        var actions = Actions(window, name);
        var pin = Pin(window, name);
        var strip = ActionStrip(actions);
        var titleAtRest = InWindow(window, title);
        var rowAtRest = InWindow(window, row);
        AssertCollapsed(strip);

        window.MouseMove(titleAtRest.Center);
        Settle(window);
        var titleOnHover = InWindow(window, title);
        var stripOnHover = InWindow(window, strip);
        var pinSlot = InWindow(window, pin);
        var menuSlot = InWindow(window, actions);
        Assert.Equal(1, strip.Opacity);
        Assert.True(strip.IsHitTestVisible);
        Assert.True(BrightPixels(window, pin));
        Assert.True(BrightPixels(window, actions));
        Assert.True(pinSlot.Width > 0 && menuSlot.Width > 0);
        Assert.Equal(titleAtRest.Width - titleOnHover.Width, stripOnHover.Width, 1);
        Assert.Equal(titleAtRest.Position, titleOnHover.Position);
        Assert.Equal(rowAtRest, InWindow(window, row));

        Park(window);
        AssertCollapsed(strip);
        Assert.Equal(titleAtRest, InWindow(window, title));
        Assert.Equal(rowAtRest, InWindow(window, row));
        using var frame = window.CaptureRenderedFrame()!;
        var pixels = Pixels(frame);
        var background = Color(window, name == Selected ? "SidebarSelected" : "Sidebar");
        foreach (var slot in new[] { pinSlot, menuSlot })
            for (var y = slot.Top + 2; y < slot.Bottom - 2; y++)
                for (var x = slot.Left + 2; x < slot.Right - 2; x++)
                    Assert.Equal(background, pixels.At(new Point(x, y)));
        output.WriteLine($"{name}: title {titleAtRest.Width} DIP at rest, {titleOnHover.Width} DIP on hover; " +
            $"strip {stripOnHover.Width} DIP on hover; both action slots rendered blank after exit.");
    }

    private static void AssertCollapsed(Grid strip)
    {
        Assert.Equal(0, strip.Bounds.Width);
        Assert.Equal(0, strip.Opacity);
        Assert.False(strip.IsHitTestVisible);
    }

    [AvaloniaFact]
    public async Task RealPointerClickAndKeyboardOpenTheActionsMenu()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model) = (fixture.Window, fixture.Model);
        Park(window);

        // Pointer: reveal the ellipsis by moving over the title, then click it for real.
        var actions = Actions(window, Inactive);
        var flyout = Assert.IsType<MenuFlyout>(actions.Flyout);
        window.MouseMove(InWindow(window, Title(window, Inactive)).Center);
        Settle(window);
        var point = InWindow(window, actions).Center;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Settle(window);
        Assert.True(flyout.IsOpen, "a real click on … must open the chat actions menu");
        Assert.Equal(Selected, model.Selected?.Title);
        flyout.Hide();
        Settle(window);
        Assert.False(flyout.IsOpen);

        // Exiting after a mouse click must not keep either action exposed through pointer focus.
        Park(window);
        var strip = ActionStrip(actions);
        AssertCollapsed(strip);

        // Real Tab traversal from the title reaches the pin and ellipsis, then Enter opens it.
        Assert.True(OpenButton(window, Inactive).Focus(NavigationMethod.Tab), "title accepts keyboard focus");
        Settle(window);
        Assert.Equal(1, strip.Opacity);
        Tab(window);
        Assert.True(Pin(window, Inactive).IsFocused, $"Tab from title went to {FocusTarget(window)}");
        Assert.Equal(1, strip.Opacity);
        // The menu must be reachable without leaving this row's action strip.
        var actionCount = strip.Children.OfType<Button>().Count();
        for (var i = 1; i < actionCount && !actions.IsFocused; i++)
        {
            Tab(window);
            Assert.Contains(window.FocusManager?.GetFocusedElement(), strip.Children);
            Assert.Equal(1, strip.Opacity);
        }
        Assert.True(actions.IsFocused, $"Tab through the strip went to {FocusTarget(window)}");
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Settle(window);
        Assert.True(flyout.IsOpen, "Enter on focused … must open the chat actions menu");
        Assert.Equal("Pin", flyout.Items.OfType<MenuItem>().First().Header);
        flyout.Hide();
        Settle(window);
        Assert.Equal(Selected, model.Selected?.Title);
    }

    [AvaloniaFact]
    public async Task DaylightThemeKeepsTheSameStructureWithThemeColors()
    {
        await using var fixture = await Fixture.StartAsync();
        var window = fixture.Window;
        Palette.Apply(window, "daylight");
        Settle(window);
        Park(window);
        var row = Row(window, Selected);
        Assert.Equal(Color(window, "SidebarSelected"), SolidColor(row.Background));
        Assert.NotEqual(Avalonia.Media.Color.Parse("#303439"), SolidColor(row.Background));
        Assert.Equal(Color(window, "Orange"), SolidColor(Rail(row).Background));
        Assert.Equal(Color(window, "Strong"), SolidColor(Title(window, Selected).Foreground));
        AssertCollapsed(ActionStrip(Actions(window, Inactive)));
        foreach (var name in Palette.Names)
        {
            Palette.Apply(window, name);
            Settle(window);
            Assert.True(window.TryFindResource("SidebarSelected", window.ActualThemeVariant, out var brush) && brush is ISolidColorBrush,
                $"{name} must supply SidebarSelected");
        }
    }

    /// <summary>Writes the reviewed crop of the sidebar; opt-in so normal runs never touch docs.</summary>
    [AvaloniaFact(Skip = "Set CERCANO_CAPTURE_VISUALS=1 to write the sidebar review PNG.", SkipUnless = nameof(CaptureEnabled))]
    public async Task CaptureSidebarForReview()
    {
        await using var fixture = await Fixture.StartAsync();
        var window = fixture.Window;
        Park(window);
        window.MouseMove(InWindow(window, Title(window, "Terrain")).Center);
        Settle(window);
        var pane = InWindow(window, Named<Grid>(window, "ProjectsPane"));
        using var frame = window.CaptureRenderedFrame()!;
        var path = System.IO.Path.Combine(RepoRoot(), "docs", "features", "desktop", "transcript", "sidebar-current.png");
        var scale = frame.PixelSize.Width / window.Bounds.Width;
        var crop = new PixelRect((int)(pane.X * scale), 0, (int)(pane.Width * scale), (int)((pane.Bottom) * scale));
        using var source = new MemoryStream();
        frame.Save(source, PngBitmapEncoderOptions.Default);
        source.Position = 0;
        using var skia = SkiaSharp.SKBitmap.Decode(source);
        using var cropped = new SkiaSharp.SKBitmap(crop.Width, crop.Height);
        Assert.True(skia.ExtractSubset(cropped, new SkiaSharp.SKRectI(crop.X, crop.Y, crop.Right, crop.Bottom)));
        using var image = SkiaSharp.SKImage.FromBitmap(cropped);
        using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        await File.WriteAllBytesAsync(path, data.ToArray());
        output.WriteLine($"wrote {path} {crop.Width}x{crop.Height}");
    }

    public static bool CaptureEnabled => Environment.GetEnvironmentVariable("CERCANO_CAPTURE_VISUALS") == "1";

    private void Probe(Window window)
    {
        foreach (var name in new[] { Selected, Inactive })
        {
            var row = Row(window, name);
            var title = Title(window, name);
            var actions = Actions(window, name);
            output.WriteLine($"[{name}] row classes={string.Join(",", row.Classes)} bg={row.Background} radius={row.CornerRadius} box={InWindow(window, row)} title box={InWindow(window, Title(window, name))}");
            ProbeFont(title);
            output.WriteLine($"  strip opacity={ActionStrip(actions).Opacity} fg={actions.Foreground} bg={actions.Background} box={InWindow(window, actions)}");
        }
        var recapLabel = Named<Border>(window, "SidebarRecap").GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "RECAP");
        foreach (var project in Visible<TextBlock>(window).Where(t => t.Classes.Contains("project-name")))
            ProbeFont(project);
        ProbeFont(recapLabel);
        ProbeFont(Named<TextBlock>(window, "SidebarRecapTitle"));
        ProbeFont(Named<TextBlock>(window, "SidebarRecapText"));
        output.WriteLine($"pitch={InWindow(window, Title(window, "Motile Unit Routing")).Top - InWindow(window, Title(window, Inactive)).Top}");
    }

    private void ProbeFont(TextBlock text)
    {
        var faces = GlyphRuns(text).Select(run => $"{run.GlyphTypeface.FamilyName} ({run.GlyphTypeface.Weight}, {run.FontRenderingEmSize} DIP)").Distinct();
        output.WriteLine($"  '{text.Text}' faces={string.Join(", ", faces)} font={text.FontFamily} weight={text.FontWeight} size={text.FontSize} fg={text.Foreground}");
    }

    private static IEnumerable<GlyphRun> GlyphRuns(TextBlock text) =>
        text.TextLayout.TextLines.SelectMany(line => line.TextRuns).OfType<ShapedTextRun>().Select(run => run.GlyphRun);

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (Directory.Exists(System.IO.Path.Combine(dir.FullName, "docs", "features", "desktop", "transcript"))) return dir.FullName;
        throw new DirectoryNotFoundException("repository root");
    }

    private static void AssertSidebarFont(TextBlock text, double nonMacSize)
    {
        if (OperatingSystem.IsMacOS())
        {
            Assert.Equal(13, text.FontSize);
            var runs = GlyphRuns(text).ToArray();
            Assert.NotEmpty(runs);
            Assert.All(runs, run =>
            {
                Assert.Equal("Menlo", run.GlyphTypeface.FamilyName);
                Assert.Equal(13, run.FontRenderingEmSize);
            });
        }
        else
        {
            Assert.Equal(nonMacSize, text.FontSize);
            Assert.False(Monospace(text.FontFamily), $"{text.Text} font {text.FontFamily} must remain proportional");
        }
    }

    private static void AssertRecapFont(TextBlock text)
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.False(Monospace(text.FontFamily));
            return;
        }

        var runs = GlyphRuns(text).ToArray();
        Assert.NotEmpty(runs);
        Assert.All(runs, run => Assert.Equal("Menlo", run.GlyphTypeface.FamilyName));
    }

    private static bool Monospace(FontFamily family) =>
        family.ToString().Contains("Menlo", StringComparison.OrdinalIgnoreCase) ||
        family.ToString().Contains("mono", StringComparison.OrdinalIgnoreCase) ||
        family.ToString().Contains("Consolas", StringComparison.OrdinalIgnoreCase);

    private static Color SolidColor(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private static Color Color(Window window, string key) =>
        window.TryFindResource(key, window.ActualThemeVariant, out var value) && value is ISolidColorBrush b
            ? b.Color : throw new Xunit.Sdk.XunitException($"missing brush {key}");

    private static bool BrightPixels(Window window, Control control)
    {
        Settle(window);
        using var frame = window.CaptureRenderedFrame()!;
        var pixels = Pixels(frame);
        var box = InWindow(window, control);
        var background = pixels.At(new Point(box.Left + 1, box.Top + 1));
        for (var y = box.Top + 1; y < box.Bottom - 1; y += 0.5)
            for (var x = box.Left + 1; x < box.Right - 1; x += 0.5)
            {
                var c = pixels.At(new Point(x, y));
                if (Math.Abs(c.R - background.R) + Math.Abs(c.G - background.G) + Math.Abs(c.B - background.B) > 60) return true;
            }
        return false;
    }

    private sealed record PixelGrid(byte[] Data, int Width, int Stride, double Scale, bool Bgra)
    {
        public Color At(Point p)
        {
            var (x, y) = ((int)(p.X * Scale), (int)(p.Y * Scale));
            var i = y * Stride + x * 4;
            return Bgra ? Avalonia.Media.Color.FromRgb(Data[i + 2], Data[i + 1], Data[i])
                : Avalonia.Media.Color.FromRgb(Data[i], Data[i + 1], Data[i + 2]);
        }
    }

    private static PixelGrid Pixels(WriteableBitmap frame)
    {
        using var buffer = frame.Lock();
        var bgra = buffer.Format == Avalonia.Platform.PixelFormat.Bgra8888;
        Assert.True(bgra || buffer.Format == Avalonia.Platform.PixelFormat.Rgba8888, $"format {buffer.Format}");
        var data = new byte[buffer.RowBytes * buffer.Size.Height];
        System.Runtime.InteropServices.Marshal.Copy(buffer.Address, data, 0, data.Length);
        return new(data, buffer.Size.Width, buffer.RowBytes, buffer.Size.Width / frame.Size.Width, bgra);
    }

    private static void Park(Window window)
    {
        window.MouseMove(new Point(InWindow(window, Named<Grid>(window, "ProjectsPane")).Right + 400, 400));
        Settle(window);
    }

    private static IEnumerable<T> Visible<T>(Window window) where T : Control
    {
        window.UpdateLayout();
        return Named<Grid>(window, "ProjectsPane").GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);
    }

    private static TextBlock Title(Window window, string title) =>
        Assert.Single(Visible<TextBlock>(window), t => t.Classes.Contains("chat-title") && t.Text == title);

    private static Button OpenButton(Window window, string title) =>
        Title(window, title).GetVisualAncestors().OfType<Button>().First();

    private static Border Row(Window window, string title) =>
        Title(window, title).GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("chat-row"));

    private static Border Rail(Border row) =>
        Assert.Single(row.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("chat-rail"));

    private static Button Actions(Window window, string title) =>
        Assert.Single(Row(window, title).GetVisualDescendants().OfType<Button>(), b => AutomationProperties.GetName(b) == "Chat actions");

    private static Button Pin(Window window, string title) =>
        Assert.Single(Row(window, title).GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("pin"));

    private static Grid ActionStrip(Button button) => Assert.IsType<Grid>(button.Parent);

    private static string FocusTarget(Window window) => window.FocusManager?.GetFocusedElement() is Control c
        ? $"{c.GetType().Name}#{c.Name} [{string.Join(",", c.Classes)}] {c.DataContext}"
        : "no control";

    private static void Tab(Window window)
    {
        window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Settle(window);
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static Rect InWindow(Window window, Control control)
    {
        var origin = control.TranslatePoint(default, window);
        Assert.True(origin.HasValue, $"{control} must be attached");
        return new Rect(origin.Value, control.Bounds.Size);
    }

    private static T Named<T>(Window window, string name) where T : Control =>
        Assert.IsAssignableFrom<T>(window.FindControl<T>(name));

    private sealed class Fixture : IAsyncDisposable
    {
        public required MainWindow Window { get; init; }
        public required WorkspaceViewModel Model { get; init; }
        private DirectoryInfo? root;
        private Session? session;

        public static async Task<Fixture> StartAsync()
        {
            // Synthetic projects and chats only; nothing from the user's machine.
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var lunie = System.IO.Path.Combine(home, "git_repos", "lunie");
            var traffic = System.IO.Path.Combine(home, "git_repos", "traffic-lab");
            var activity = DateTimeOffset.UtcNow;
            List<ChatSummary> chats =
            [
                new("model", "Model + Animation", lunie, "Updated the animation timing.", activity),
                new("traffic", Selected, traffic, "163 tests and 9 replays passed. 4 reports reviewed. Collision checks started. Still open: outside write and clearance limits.", activity),
                new("general", Inactive, traffic, "", activity),
                new("routing", "Motile Unit Routing", traffic, "Adjusted routes around obstacles.", activity),
                new("shadows", "Shadows + Lighting", traffic, "Checked shadows at low light.", activity),
                new("terrain", "Terrain", traffic, "Compared two height maps.", activity),
                new("camera", "Camera Controls", traffic, "Changed the zoom limits.", activity),
                new("path", "Pathfinding", traffic, "Reviewed the latest project changes.", activity)
            ];
            var session = new Session(chats);
            var root = Directory.CreateTempSubdirectory("desktop-sidebar-style-");
            var model = new WorkspaceViewModel();
            await model.LoadAsync(session, "fixture", CancellationToken.None);
            await model.ConfigureNavigationAsync("fixture", new ChatNavigation(System.IO.Path.Combine(root.FullName, "navigation.json")));
            model.Selected = model.Chats.Single(c => c.Id == "traffic");
            await model.HistoryLoaded;
            var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
            Palette.Apply(window, Palette.Names[0]); // the user's default dark theme
            window.Show();
            Settle(window);
            return new() { Window = window, Model = model, root = root, session = session };
        }

        public ValueTask DisposeAsync()
        {
            Window.Close();
            session?.Dispose();
            root?.Delete(recursive: true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Session(IReadOnlyList<ChatSummary> chats) : IAgentSession
    {
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult(chats);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            yield return new(false, [new() { Id = $"{id}-turn", Role = "assistant", Content = $"History for {id}" }]);
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
