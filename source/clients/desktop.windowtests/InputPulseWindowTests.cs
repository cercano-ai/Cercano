using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cercano.Desktop.Tests;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.WindowTests;

public sealed class InputPulseWindowTests
{
    private const string Pending = "fixture-chat";
    private const string Other = "other-chat";
    private const string Request = "fixture-input";

    [AvaloniaFact]
    public async Task BackgroundRequestPaintsFullHeaderAndOnlyItsWaitingRowThenRestoresBothCopies()
    {
        await WithWindow(async f =>
        {
            var window = f.Window;
            var rows = Rows(window, Pending);
            Assert.Equal(2, rows.Length);
            var other = Assert.Single(Rows(window, Other));
            Assert.Equal(Other, f.Model.Selected?.Id);
            var list = window.FindControl<ListBox>("ChatList")!;
            var left = new Point(2, 14);
            var right = new Point(window.Bounds.Width - 2, 14);
            using var before = window.CaptureRenderedFrame()!;
            Assert.Equal(Resource(window, "Deep"), Pixel(before, left));

            await f.Open();
            // Wait for the real window to consume the event; no frame pump calls into the pulse.
            await Until(() =>
            {
                using var frame = window.CaptureRenderedFrame()!;
                return Pixel(frame, left) != Pixel(before, left);
            }, "The background request did not paint the title bar.");
            Settle(window);
            using var active = window.CaptureRenderedFrame()!;
            Assert.Equal(Pixel(active, left), Pixel(active, right));
            // Both copies give way to one row above the list.
            var waiting = Assert.Single(Rows(window, Pending));
            Assert.False(list.IsVisualAncestorOf(waiting));
            Assert.Equal(Pixel(active, left), Pixel(active, Swatch(window, waiting)));
            other = Assert.Single(Rows(window, Other));
            Assert.True(list.IsVisualAncestorOf(other));
            Assert.Equal(Pixel(before, left), Resource(window, "Deep"));
            Assert.NotEqual(Pixel(active, left), Pixel(active, Swatch(window, other)));
            Assert.Null(PulseLayer(other).Background);

            await f.Clear();
            await Until(() =>
            {
                Settle(window);
                using var frame = window.CaptureRenderedFrame()!;
                var restored = Rows(window, Pending);
                return Pixel(frame, left) == Pixel(before, left) && restored.Length == 2 && restored.All(row =>
                    list.IsVisualAncestorOf(row) && PulseLayer(row).Background == null &&
                    Pixel(frame, Swatch(window, row)) == Pixel(before, Swatch(window, row)));
            }, "Clearing the request did not restore the header and both copies.");
            Assert.False(window.InputPulseRunning);
        });
    }

    [AvaloniaFact]
    public async Task TickerTracksOnlyVisiblePendingWorkspaceAndUsesCurrentPalette()
    {
        await WithWindow(async f =>
        {
            var window = f.Window;
            var header = window.FindControl<Border>("HeaderDragSurface")!;
            Assert.False(window.InputPulseRunning);
            await f.Open();
            Assert.True(window.InputPulseRunning);
            var brush = Assert.IsAssignableFrom<ISolidColorBrush>(header.Background);
            var initial = brush.Color;
            await Until(() => brush.Color != initial, "The pulse timer never advanced the shared brush.");

            Palette.Apply(window, "synthwave"); // Same theme variant; resource colors still change.
            await Until(() => InPulseRange(brush.Color), "The pulse did not adopt the new dark palette.");
            Palette.Apply(window, "daylight");
            await Until(() => InPulseRange(brush.Color), "The pulse did not adopt the light palette.");
            Assert.Same(brush, header.Background);

            window.WindowState = WindowState.Minimized;
            Assert.False(window.InputPulseRunning);
            window.WindowState = WindowState.Normal;
            Assert.True(window.InputPulseRunning);
            window.Hide();
            Assert.False(window.InputPulseRunning);
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(header.Background).Color);
            Assert.All(Rows(window, Pending), row => Assert.Null(PulseLayer(row).Background));
            window.Show();
            Settle(window);
            await Until(() => window.InputPulseRunning, "Showing a pending window did not restart its pulse.");
            Assert.All(Rows(window, Pending), row => Assert.Same(brush, PulseLayer(row).Background));

            window.DataContext = null;
            Assert.False(window.InputPulseRunning);
            await f.Clear();
            await Until(() => !f.Model.HasPendingInput, "The detached workspace did not clear its request.");
            await f.Open();
            Assert.False(window.InputPulseRunning);
            window.DataContext = f.Model;
            Assert.True(window.InputPulseRunning);
            window.Close();
            Assert.False(window.InputPulseRunning);

            bool InPulseRange(Color color)
            {
                var deep = Resource(window, "Deep");
                var accent = Resource(window, "Lime");
                static bool Within(byte actual, byte a, byte b)
                {
                    var low = (byte)(a + (b - a) * .12);
                    var high = (byte)(a + (b - a) * .36);
                    return actual >= Math.Min(low, high) && actual <= Math.Max(low, high);
                }
                return Within(color.R, deep.R, accent.R) && Within(color.G, deep.G, accent.G) && Within(color.B, deep.B, accent.B);
            }
        });
    }

    [AvaloniaFact]
    public async Task PendingRowsKeepSelectionAndActionsAndFollowRealizedEntries()
    {
        await WithWindow(async f =>
        {
            var window = f.Window;
            await f.Open();
            f.Model.Selected = f.Model.Chats.Single(c => c.Id == Pending);
            await f.Model.HistoryLoaded;
            Settle(window);
            var selected = Assert.Single(Rows(window, Pending));
            Assert.Equal(Resource(window, "Navy"), Assert.IsAssignableFrom<ISolidColorBrush>(selected.Background).Color);
            Assert.NotNull(PulseLayer(selected).Background);
            Assert.True(selected.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("chat-rail")).IsVisible);

            f.Model.Selected = f.Model.Chats.Single(c => c.Id == Other);
            await f.Model.HistoryLoaded;
            Settle(window);
            var target = Rows(window, Pending)[0];
            window.MouseMove(Swatch(window, target));
            Settle(window);
            Assert.Equal(Resource(window, "SidebarHover"), Assert.IsAssignableFrom<ISolidColorBrush>(target.Background).Color);
            // Rows have no … menu; hovering the pending row's pin keeps the actions shown without selecting.
            Assert.DoesNotContain(target.GetVisualDescendants().OfType<Button>(), b => b.Flyout != null);
            var pin = target.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ChatPin");
            var point = pin.TranslatePoint(new Point(pin.Bounds.Width / 2, pin.Bounds.Height / 2), window)!.Value;
            window.MouseMove(point);
            Settle(window);
            Assert.Equal(1, Assert.IsType<Grid>(pin.Parent).Opacity);
            Assert.Equal(Other, f.Model.Selected?.Id);
            window.MouseMove(new Point(window.Bounds.Width - 2, 14));

            f.Model.Query = "Other chat";
            Settle(window);
            Assert.NotNull(PulseLayer(Assert.Single(Rows(window, Pending))).Background); // search never hides a waiting chat
            Assert.Null(PulseLayer(Assert.Single(Rows(window, Other))).Background);
            Assert.True(window.InputPulseRunning);
            f.Model.Query = "";
            Settle(window);
            Assert.NotNull(PulseLayer(Assert.Single(Rows(window, Pending))).Background);
            await f.Clear();
            await Until(() => !f.Model.HasPendingInput, "The request did not clear.");
            Settle(window);
            var restored = Rows(window, Pending);
            Assert.Equal(2, restored.Length);
            Assert.All(restored, row => Assert.Null(PulseLayer(row).Background));
        });
    }

    [AvaloniaFact]
    public async Task ListedPausePaintsHeaderAndAnUnopenedChatThenClears()
    {
        Wire.Conversation[] listed =
        [
            new() { Id = Pending, Title = "Paused before restart", AutonomyPaused = true },
            new() { Id = Other, Title = "Other chat" }
        ];
        await WithWindow(async f =>
        {
            var window = f.Window;
            var row = Assert.Single(Rows(window, Pending)); // only the folder copy: never opened
            var other = Rows(window, Other)[0];
            Assert.True(window.InputPulseRunning);
            var left = new Point(2, 14);
            using (var active = window.CaptureRenderedFrame()!)
            {
                Assert.NotEqual(Resource(window, "Deep"), Pixel(active, left));
                Assert.Equal(Pixel(active, left), Pixel(active, Swatch(window, row)));
                Assert.NotEqual(Pixel(active, left), Pixel(active, Swatch(window, other)));
            }

            listed[0].AutonomyPaused = false; // answered in another client
            await f.Model.RefreshMetadataAsync();
            Settle(window);
            Assert.False(window.InputPulseRunning);
            using (var idle = window.CaptureRenderedFrame()!)
                Assert.Equal(Resource(window, "Deep"), Pixel(idle, left));
            Assert.All(Rows(window, Pending), r => Assert.Null(PulseLayer(r).Background));

            listed[0].AutonomyPaused = true;
            await f.Model.RefreshMetadataAsync();
            Settle(window);
            Assert.True(window.InputPulseRunning);
            Assert.NotNull(PulseLayer(Assert.Single(Rows(window, Pending))).Background);

            // Deleted elsewhere while paused: one refresh drops both the row and the alert.
            listed[0] = new() { Id = "replacement", Title = "Replacement" };
            await f.Model.RefreshMetadataAsync();
            Settle(window);
            Assert.Empty(Rows(window, Pending));
            Assert.False(window.InputPulseRunning);
        }, listed);
    }

    [AvaloniaFact]
    public async Task HeaderPulsesOnlyWhileInactiveAndSidebarKeepsPulsing()
    {
        await WithWindow(async f =>
        {
            var window = f.Window;
            var header = window.FindControl<Border>("HeaderDragSurface")!;
            var app = window.FindControl<Grid>("AppHeader")!;
            var left = new Point(2, 14);
            var rows = Rows(window, Pending);
            Assert.Equal(2, rows.Length);
            Focus(window, true);
            using var idle = window.CaptureRenderedFrame()!;
            await f.Open();
            Settle(window);
            rows = [Assert.Single(Rows(window, Pending))];

            // Focused: normal title bar, but the waiting row still pulses with the shared brush.
            Assert.True(window.InputPulseRunning);
            AssertHeader(false);
            Assert.All(rows, row => Assert.Same(PulseBrush(), PulseLayer(row).Background));
            Assert.All(rows, row => Assert.Contains("input-pending", row.Classes));

            // Deactivation switches the header on at once, without any model change.
            Focus(window, false);
            AssertHeader(true);
            Assert.True(f.Model.NeedsInput(Pending));
            Assert.All(rows, row => Assert.Same(PulseBrush(), PulseLayer(row).Background));

            // Reactivation restores the normal title at once and does not clear the attention.
            Focus(window, true);
            AssertHeader(false);
            Assert.True(window.InputPulseRunning);
            Assert.True(f.Model.NeedsInput(Pending));
            Assert.All(rows, row => Assert.Same(PulseBrush(), PulseLayer(row).Background));

            // Resolving while inactive clears both surfaces.
            Focus(window, false);
            AssertHeader(true);
            await f.Clear();
            await Until(() => !window.InputPulseRunning, "Resolving the request did not stop the pulse.");
            Settle(window);
            AssertHeader(false);
            rows = Rows(window, Pending);
            Assert.Equal(2, rows.Length);
            Assert.All(rows, row => Assert.Null(PulseLayer(row).Background));
            Focus(window, true);
            AssertHeader(false);

            ISolidColorBrush PulseBrush() => Assert.IsAssignableFrom<ISolidColorBrush>(PulseLayer(rows[0]).Background);
            void AssertHeader(bool pulsing)
            {
                Assert.Equal(pulsing, app.Classes.Contains("input-pending"));
                if (pulsing) Assert.Same(PulseLayer(rows[0]).Background, header.Background);
                else Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(header.Background).Color);
                using var frame = window.CaptureRenderedFrame()!;
                Assert.Equal(!pulsing, Pixel(frame, left) == Pixel(idle, left));
            }
        });
    }

    [AvaloniaFact]
    public async Task ReturningKeepsTheRowOfAnAttachedChatTheListOmitsWhileItNeedsInput()
    {
        const string second = "second-chat";
        Wire.Conversation[] listed = [new() { Id = Pending, Title = "Unrelated" }];
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var root = Directory.CreateTempSubdirectory("desktop-input-pulse-second-");
        try
        {
            await using var agent = await LoopbackAgent.StartAsync(deadline.Token, credentialsDisabled: true,
                viewer: new(new() { HostInstance = "fixture", Contract = "contract", SchemaVersion = 1 }),
                inputs: new(new Wire.InputRequestState { ConversationId = second, Snapshot = true }), conversations: listed);
            var tokenFile = Path.Combine(root.FullName, "token");
            File.WriteAllText(tokenFile, new string('a', 64));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead);
            var selection = Path.Combine(root.FullName, "owner.json");
            var identity = new Wire.LifecycleIdentity
            { Host = "fixture", Contract = "contract", Schema = 1, Build = "a", Store = Path.Combine(root.FullName, "store") };
            File.WriteAllText(selection, JsonSerializer.Serialize(new { Identity = identity, Endpoint = agent.Address,
                TokenFile = tokenFile, Conversation = second, Epoch = "current" }));
            using var next = await AgentSession.AttachPinnedAsync(selection, deadline.Token);
            await WithWindow(async f =>
            {
                var window = f.Window;
                f.Model.AcquireChat = _ => Task.FromResult<IAgentSession>(next);
                f.Model.AdoptChat = _ => { };
                Assert.True(await f.Model.StartChat()); // Other stays attached in the background
                await f.Model.HistoryLoaded;
                await f.Changes.WriteAsync(new() { ConversationId = Other, Snapshot = true,
                    Opened = { new Wire.InputRequest { Id = Request, Kind = "authentication", Question = "Sign in?" } } });
                await Until(() => f.Model.NeedsInput(Other), "The background request never reached the workspace.");
                Settle(window);
                Assert.True(window.FindControl<Grid>("AppHeader")!.Classes.Contains("input-pending"));
                Assert.NotNull(PulseLayer(Assert.Single(Rows(window, Other))).Background);

                Focus(window, true);
                await f.Model.RefreshMetadataAsync();
                Settle(window);
                Assert.True(f.Model.NeedsInput(Other));
                Assert.NotNull(PulseLayer(Assert.Single(Rows(window, Other))).Background);
                Assert.Equal(second, f.Model.Selected?.Id); // nothing was opened for the user

                // Once answered, the list decides again.
                await f.Changes.WriteAsync(new() { ConversationId = Other, ClosedId = Request });
                await Until(() => !f.Model.HasPendingInput, "The background request did not clear.");
                await f.Model.RefreshMetadataAsync();
                Settle(window);
                Assert.Empty(Rows(window, Other));
            }, listed);
        }
        finally { Directory.Delete(root.FullName, recursive: true); }
    }

    // Raise the platform's own activation callback, as an OS focus change would. Headless
    // Activate() on another window does not deactivate this one.
    private static void Focus(Window window, bool active)
    {
        var callback = typeof(IWindowBaseImpl).GetProperty(active ? "Activated" : "Deactivated")!
            .GetValue(window.PlatformImpl) as Action;
        Assert.NotNull(callback);
        callback();
        Settle((MainWindow)window);
        Assert.Equal(active, window.IsActive);
    }

    private static Border PulseLayer(Border row) => row.GetVisualDescendants().OfType<Border>()
        .Single(b => b.Classes.Contains("input-pulse-layer"));

    private static async Task WithWindow(Func<Fixture, Task> test, Wire.Conversation[]? listed = null)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var root = Directory.CreateTempSubdirectory("desktop-input-pulse-");
        try
        {
            var changes = Channel.CreateUnbounded<Wire.InputRequestState>();
            await using var agent = await LoopbackAgent.StartAsync(deadline.Token, credentialsDisabled: true,
                viewer: new(new() { HostInstance = "fixture", Contract = "contract", SchemaVersion = 1 }),
                inputs: new(new Wire.InputRequestState { ConversationId = Pending, Snapshot = true }) { Changes = changes }, conversations: listed);
            var identity = new Wire.LifecycleIdentity
            { Host = "fixture", Contract = "contract", Schema = 1, Build = "a", Store = Path.Combine(root.FullName, "store") };
            var tokenFile = Path.Combine(root.FullName, "token");
            File.WriteAllText(tokenFile, new string('a', 64));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead);
            var selection = Path.Combine(root.FullName, "owner.json");
            File.WriteAllText(selection, JsonSerializer.Serialize(new { Identity = identity, Endpoint = agent.Address,
                TokenFile = tokenFile, Conversation = listed == null ? Pending : Other, Epoch = "current" }));
            using var session = await AgentSession.AttachPinnedAsync(selection, deadline.Token);
            var model = new WorkspaceViewModel();
            await model.LoadAsync(session, agent.Address, deadline.Token);
            await model.ConfigureNavigationAsync("fixture", new ChatNavigation(Path.Combine(root.FullName, "navigation.json")));
            if (listed == null) model.OpenChat(model.Chats.Single(c => c.Id == Pending));
            model.Selected = model.Chats.Single(c => c.Id == Other);
            await model.HistoryLoaded;
            var window = new MainWindow { DataContext = model };
            Palette.Apply(window, Palette.Names[0]);
            try
            {
                window.Show();
                Settle(window);
                Focus(window, false); // The title bar pulse is for a background window.
                await test(new(window, model, session, changes.Writer));
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root.FullName, recursive: true); }
    }

    private sealed record Fixture(MainWindow Window, WorkspaceViewModel Model, AgentSession Session,
        ChannelWriter<Wire.InputRequestState> Changes)
    {
        public async Task Open()
        {
            await Changes.WriteAsync(new() { ConversationId = Pending,
                Opened = { new Wire.InputRequest { Id = Request, Kind = "authentication", Question = "Sign in?" } } });
            await Until(() => Session.InputQuestions().RequestIds.Contains(Request) && Model.NeedsInput(Pending),
                "The fixture request never reached the workspace.");
        }

        public ValueTask Clear() => Changes.WriteAsync(new() { ConversationId = Pending, ClosedId = Request });
    }

    private static async Task Until(Func<bool> ready, string failure)
    {
        var start = System.Diagnostics.Stopwatch.StartNew();
        while (start.Elapsed < TimeSpan.FromSeconds(3))
        {
            if (ready()) return;
            await Task.Delay(20);
        }
        Assert.Fail(failure);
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

    private static Color Resource(Window window, string key) => ((ISolidColorBrush)window.Resources[key]!).Color;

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
