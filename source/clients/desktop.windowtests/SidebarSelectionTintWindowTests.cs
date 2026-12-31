using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cercano.Desktop.Tests;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.WindowTests;

public sealed class SidebarSelectionTintWindowTests(ITestOutputHelper output)
{
    private const string Pending = "fixture-chat";
    private const string Other = "other-chat";
    private const string Request = "fixture-input";

    /// <summary>
    /// The selected chat row renders a clear tint of the palette's own Cyan in every palette (it used to
    /// render the surface/border blend, which is grey or green, and olive under the Lime attention pulse).
    /// Hover keeps its own fill, the selected text stays readable, and the pulse keeps its Lime brush.
    /// </summary>
    [AvaloniaFact]
    public async Task SelectedChatRendersCyanTintAcrossThemesAndUnderAttention()
    {
        await WithWindow(async (window, model, open) =>
        {
            model.Selected = model.Chats.Single(c => c.Id == Pending);
            await model.HistoryLoaded;
            foreach (var name in Palette.Names)
            {
                Palette.Apply(window, name);
                Park(window);
                var row = Rows(window, Pending)[0];
                using var frame = window.CaptureRenderedFrame()!;
                var pixel = Pixel(frame, Swatch(window, row));
                output.WriteLine($"{name}: SidebarSelected={Resource(window, "SidebarSelected")} rendered={pixel}");
                Assert.Equal(Resource(window, "SidebarSelected"), pixel);
                AssertTowardCyan(window, pixel, name);
                Assert.NotEqual(Resource(window, "SidebarHover"), Resource(window, "SidebarSelected"));
                var title = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("chat-title"));
                var ink = Assert.IsAssignableFrom<ISolidColorBrush>(title.Foreground).Color;
                Assert.True(Contrast(ink, pixel) >= 4.5, $"{name}: title {ink} on {pixel} contrast {Contrast(ink, pixel):F2}");
            }

            Palette.Apply(window, Palette.Names[0]);
            Park(window);
            await open();
            Settle(window);
            var selected = Rows(window, Pending)[0];
            var pulse = Assert.IsAssignableFrom<ISolidColorBrush>(PulseLayer(selected).Background);
            Assert.True(window.InputPulseRunning);
            Assert.Contains("input-pending", selected.Classes);
            Assert.Equal(Resource(window, "SidebarSelected"), Assert.IsAssignableFrom<ISolidColorBrush>(selected.Background).Color);
            Assert.True(pulse.Color.G > pulse.Color.B, $"pulse {pulse.Color} must keep the Lime attention hue");
            using var pending = window.CaptureRenderedFrame()!;
            var composite = Pixel(pending, Swatch(window, selected));
            output.WriteLine($"selected+attention rendered={composite} pulse={pulse.Color}");
            Assert.NotEqual(Resource(window, "SidebarSelected"), composite); // the pulse still shows on the selected row
        });

        // The fill moves from the theme's Sidebar toward the theme's own Cyan, whatever its hue.
        static void AssertTowardCyan(Window window, Color c, string name)
        {
            var (sidebar, cyan) = (Resource(window, "Sidebar"), Resource(window, "Cyan"));
            static double D(Color a, Color b) => Math.Sqrt(Math.Pow(a.R - b.R, 2) + Math.Pow(a.G - b.G, 2) + Math.Pow(a.B - b.B, 2));
            Assert.True(D(c, cyan) < D(sidebar, cyan) && D(c, sidebar) > 8, $"{name}: selected fill {c} is not a Cyan {cyan} tint of Sidebar {sidebar}");
        }
    }

    /// <summary>
    /// SidebarSelected is derived from the active palette's own Sidebar and Cyan resources, including
    /// custom themes, and follows theme switches (no fixed hue, no white lift).
    /// </summary>
    [AvaloniaFact]
    public void SelectedTintFollowsActivePaletteSidebarAndCyanIncludingCustom()
    {
        var window = new MainWindow { DataContext = new WorkspaceViewModel() };
        window.Show();
        try
        {
            var custom = new Dictionary<string, string>
            { ["bg_deep"] = "#101010", ["surface"] = "#302010", ["info"] = "#FF40C0", ["bright"] = "#FFFFE0" };
            Palette.Apply(window, "mine", custom);
            Settle(window);
            AssertDerived(window, "custom");
            var customSelected = Resource(window, "SidebarSelected");
            Assert.True(customSelected.R > customSelected.B, $"custom: {customSelected} must take the magenta Cyan, not a fixed blue");

            foreach (var name in Palette.Names)
            {
                Palette.Apply(window, name);
                Settle(window);
                AssertDerived(window, name);
                Assert.NotEqual(customSelected, Resource(window, "SidebarSelected"));
            }

            Palette.Apply(window, "mine", custom);
            Settle(window);
            Assert.Equal(customSelected, Resource(window, "SidebarSelected"));
        }
        finally { window.Close(); }

        void AssertDerived(Window w, string name)
        {
            var (sidebar, cyan, selected) = (Resource(w, "Sidebar"), Resource(w, "Cyan"), Resource(w, "SidebarSelected"));
            output.WriteLine($"{name}: Sidebar={sidebar} Cyan={cyan} SidebarSelected={selected}");
            Assert.NotEqual(sidebar, selected);
            Assert.NotEqual(Resource(w, "Lime"), selected);
            Assert.NotEqual(Resource(w, "SidebarHover"), selected);
            // Selected lies on the Sidebar->Cyan segment, nearer the Sidebar base.
            double t = Project(sidebar, cyan, selected);
            Assert.True(t > 0.05 && t < 0.5, $"{name}: {selected} is {t:F2} of the way from {sidebar} to {cyan}");
            foreach (var (s, c, v) in new[] { (sidebar.R, cyan.R, selected.R), (sidebar.G, cyan.G, selected.G), (sidebar.B, cyan.B, selected.B) })
                Assert.True(Math.Abs(s + (c - s) * t - v) <= 2.5, $"{name}: {selected} is not a Sidebar/Cyan blend ({sidebar}, {cyan})");
            var strong = Resource(w, "Strong");
            Assert.True(Contrast(strong, selected) >= 4.5, $"{name}: Strong {strong} on {selected} contrast {Contrast(strong, selected):F2}");
        }

        static double Project(Color a, Color b, Color p)
        {
            double dx = b.R - a.R, dy = b.G - a.G, dz = b.B - a.B;
            return ((p.R - a.R) * dx + (p.G - a.G) * dy + (p.B - a.B) * dz) / (dx * dx + dy * dy + dz * dz);
        }
    }

    private static double Contrast(Color a, Color b)
    {
        static double L(Color c)
        {
            static double C(byte v) { var s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
            return 0.2126 * C(c.R) + 0.7152 * C(c.G) + 0.0722 * C(c.B);
        }
        var (x, y) = (L(a), L(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static void Park(MainWindow window)
    {
        window.MouseMove(new Point(window.Bounds.Width - 2, window.Bounds.Height - 2));
        Settle(window);
    }

    private static Border PulseLayer(Border row) => row.GetVisualDescendants().OfType<Border>()
        .Single(b => b.Classes.Contains("input-pulse-layer"));

    private static async Task WithWindow(Func<MainWindow, WorkspaceViewModel, Func<Task>, Task> test)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var root = Directory.CreateTempSubdirectory("desktop-selection-tint-");
        try
        {
            var changes = Channel.CreateUnbounded<Wire.InputRequestState>();
            await using var agent = await LoopbackAgent.StartAsync(deadline.Token, credentialsDisabled: true,
                viewer: new(new() { HostInstance = "fixture", Contract = "contract", SchemaVersion = 1 }),
                inputs: new(new Wire.InputRequestState { ConversationId = Pending, Snapshot = true }) { Changes = changes });
            var identity = new Wire.LifecycleIdentity
            { Host = "fixture", Contract = "contract", Schema = 1, Build = "a", Store = Path.Combine(root.FullName, "store") };
            var tokenFile = Path.Combine(root.FullName, "token");
            File.WriteAllText(tokenFile, new string('a', 64));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead);
            var selection = Path.Combine(root.FullName, "owner.json");
            File.WriteAllText(selection, JsonSerializer.Serialize(new { Identity = identity, Endpoint = agent.Address,
                TokenFile = tokenFile, Conversation = Pending, Epoch = "current" }));
            using var session = await AgentSession.AttachPinnedAsync(selection, deadline.Token);
            var model = new WorkspaceViewModel();
            await model.LoadAsync(session, agent.Address, deadline.Token);
            await model.ConfigureNavigationAsync("fixture", new ChatNavigation(Path.Combine(root.FullName, "navigation.json")));
            model.Selected = model.Chats.Single(c => c.Id == Other);
            await model.HistoryLoaded;
            var window = new MainWindow { DataContext = model };
            Palette.Apply(window, Palette.Names[0]);
            try
            {
                window.Show();
                Settle(window);
                await test(window, model, async () =>
                {
                    await changes.Writer.WriteAsync(new() { ConversationId = Pending,
                        Opened = { new Wire.InputRequest { Id = Request, Kind = "authentication", Question = "Sign in?" } } });
                    var start = System.Diagnostics.Stopwatch.StartNew();
                    while (!model.NeedsInput(Pending) && start.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(20);
                    Assert.True(model.NeedsInput(Pending), "The fixture request never reached the workspace.");
                });
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root.FullName, recursive: true); }
    }

    private static void Settle(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static Border[] Rows(MainWindow window, string chat) => window.GetVisualDescendants().OfType<Border>()
        .Where(b => b.IsEffectivelyVisible && b.Classes.Contains("chat-row") &&
            b.DataContext is SidebarEntry entry && entry.Chat?.Id == chat).ToArray();

    private static Point Swatch(Window window, Border row) =>
        row.TranslatePoint(new Point(row.Bounds.Width - 3, row.Bounds.Height / 2), window)!.Value;

    private static Color Resource(Window window, string key) =>
        window.TryFindResource(key, window.ActualThemeVariant, out var value) && value is ISolidColorBrush b
            ? b.Color : throw new Xunit.Sdk.XunitException($"missing brush {key}");

    private static Color Pixel(WriteableBitmap frame, Point point)
    {
        using var buffer = frame.Lock();
        var scale = buffer.Size.Width / frame.Size.Width;
        var address = buffer.Address + (int)(point.Y * scale) * buffer.RowBytes + (int)(point.X * scale) * 4;
        var bgra = buffer.Format == PixelFormat.Bgra8888;
        Assert.True(bgra || buffer.Format == PixelFormat.Rgba8888);
        return Color.FromRgb(Marshal.ReadByte(address, bgra ? 2 : 0), Marshal.ReadByte(address, 1), Marshal.ReadByte(address, bgra ? 0 : 2));
    }
}
