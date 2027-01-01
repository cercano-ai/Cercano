using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.WindowTests;

// Design C: the mode icon trails the ellipsized title at one right edge for every chat whose mode
// is known; the working glyph stays before the title.
public sealed class SidebarModeIconWindowTests
{
    [AvaloniaFact]
    public async Task IdleChatsShowTheirOwnModeAndDefaultLeavesNoGap()
    {
        await using var f = await Fixture.StartAsync(new(null) { Profiles = { ["a"] = "plan", ["b"] = "autonomous", ["d"] = "custom" } });
        await f.Until(() => f.Mode("a") == ChatMode.Planning && f.Mode("b") == ChatMode.Autonomous && f.Session.Reads.Contains("d"));

        f.AssertIcon("a", "Planning mode");
        f.AssertIcon("b", "Autonomous mode");
        f.AssertIcon("c", null);
        f.AssertIcon("d", null); // an unrelated profile is not a mode icon
        var plain = f.Left(f.Title("c"));
        Assert.Equal(f.Left(f.Open("c")) + 12 + f.Open("c").BorderThickness.Left, plain, 1);
        // Titles keep their start; icons share one right edge, inside the button's padding.
        Assert.Equal(plain, f.Left(f.Title("a")), 1);
        Assert.Equal(plain, f.Left(f.Title("b")), 1);
        Assert.Equal(f.Right(f.Icon("a")), f.Right(f.Icon("b")), 1);
        Assert.Equal(f.Right(f.Open("a")) - 12, f.Right(f.Icon("a")), 1.5);
        // An ordinary chat's title may run to the padding, a moded one stops before its icon.
        Assert.Equal(f.Right(f.Open("c")) - 12 - f.Open("c").BorderThickness.Right, f.Right(f.Title("c")), 1);
        Assert.True(f.Right(f.Title("a")) + 4 <= f.Left(f.Icon("a")));
        Assert.Equal(f.Row("c").Bounds.Height, f.Row("a").Bounds.Height);
        Assert.Equal(1, f.Session.Subscriptions); // one stream for all rows
    }

    [AvaloniaFact]
    public async Task LongWorkingTitlesEllipsizeBeforeTheRightAlignedIcon()
    {
        var longTitle = string.Concat(Enumerable.Repeat("A very long chat title that cannot fit ", 6));
        var session = new Session("a") { Profiles = { ["a"] = "autonomous" }, Listed = { ["b"] = "plan" },
            Titles = { ["a"] = longTitle, ["b"] = longTitle, ["c"] = longTitle } };
        await using var f = await Fixture.StartAsync(session);
        await f.Until(() => f.Mode("a") == ChatMode.Autonomous && f.Mode("b") == ChatMode.Planning);
        f.Model.Selected = f.Model.Chats.Single(c => c.Id == "a");
        await f.Model.HistoryLoaded;
        f.Model.Draft = "Go";
        _ = f.Model.Send();
        await f.Until(() => f.Session.Turns.ContainsKey("a"));
        f.Model.Selected = f.Model.Chats.Single(c => c.Id == "c");
        f.Settle();

        var glyph = Assert.Single(f.Row("a").GetVisualDescendants().OfType<SidebarWorkingGlyph>());
        Assert.True(glyph.IsEffectivelyVisible);
        f.AssertIcon("a", "Autonomous mode");
        f.AssertIcon("b", "Planning mode");
        foreach (var id in new[] { "a", "b", "c" })
        {
            var title = f.Title(id);
            Assert.True(title.TextLayout.TextLines.Any(l => l.HasCollapsed), $"{id} is not ellipsized");
            Assert.True(f.Right(title) <= f.Right(f.Open(id)) - 12 + 0.5, $"{id} overflows the row");
            Assert.Equal(f.Row("c").Bounds.Height, f.Row(id).Bounds.Height);
        }
        // Working glyph, then title, then the icon at the shared right edge.
        Assert.True(f.Left(glyph) + glyph.Bounds.Width <= f.Left(f.Title("a")));
        Assert.True(f.Right(f.Title("a")) + 4 <= f.Left(f.Icon("a")));
        Assert.True(f.Right(f.Title("b")) + 4 <= f.Left(f.Icon("b")));
        Assert.Equal(f.Right(f.Icon("a")), f.Right(f.Icon("b")), 1);
        Assert.True(f.Right(f.Title("c")) > f.Left(f.Icon("a")), "an ordinary chat reserves no icon gap");

        // Hover reveals the actions, and the icon moves in to stay clear of them.
        var row = f.Row("b");
        f.Window.MouseMove(row.TranslatePoint(new Point(40, row.Bounds.Height / 2), f.Window)!.Value);
        f.Settle();
        var strip = row.GetVisualDescendants().OfType<Grid>().Single(g => g.Classes.Contains("chat-action-strip"));
        Assert.True(strip.Bounds.Width > 0 && strip.Opacity == 1, "actions not revealed");
        Assert.True(f.Icon("b").IsEffectivelyVisible);
        Assert.True(f.Right(f.Icon("b")) <= f.Left(strip));
        Assert.True(f.Right(f.Title("b")) + 4 <= f.Left(f.Icon("b")));
    }

    [AvaloniaFact]
    public async Task WorkingGlyphThenTitleThenIcon()
    {
        await using var f = await Fixture.StartAsync(new("a") { Profiles = { ["a"] = "autonomous" } });
        await f.Until(() => f.Mode("a") == ChatMode.Autonomous);
        f.Model.Selected = f.Model.Chats.Single(c => c.Id == "a");
        await f.Model.HistoryLoaded;
        f.Model.Draft = "Go";
        var turn = f.Model.Send();
        await f.Until(() => f.Session.Turns.ContainsKey("a"));
        f.Model.Selected = f.Model.Chats.Single(c => c.Id == "c"); // now a background chat
        f.Settle();

        var glyph = Assert.Single(f.Row("a").GetVisualDescendants().OfType<SidebarWorkingGlyph>());
        Assert.True(glyph.IsEffectivelyVisible);
        Assert.Equal("Working", AutomationProperties.GetItemStatus(f.Open("a")));
        f.AssertIcon("a", "Autonomous mode");
        Assert.True(f.Left(glyph) + glyph.Bounds.Width <= f.Left(f.Title("a")));
        Assert.Equal(f.Left(f.Title("c")) + 15, f.Left(f.Title("a")), 1); // the glyph's place is unchanged
        Assert.True(f.Right(f.Title("a")) <= f.Left(f.Icon("a")));
        Assert.Equal(f.Right(f.Open("a")) - 12, f.Right(f.Icon("a")), 1.5);

        // The turn ends the run without an event reaching this client: the row reads the mode again.
        f.Session.Profiles["a"] = "";
        f.Session.Turns["a"].Writer.Complete();
        await turn.WaitAsync(f.Deadline.Token);
        await f.Until(() => f.Mode("a") == ChatMode.Default);
        f.AssertIcon("a", null);
    }

    [AvaloniaFact]
    public async Task ChangesAreAppliedToTheRightChatAcrossSwitches()
    {
        await using var f = await Fixture.StartAsync(new(null));
        await f.Until(() => f.Session.Reads.Count >= 4);
        f.Session.Push("b", "plan");
        await f.Until(() => f.Mode("b") == ChatMode.Planning);
        f.AssertIcon("a", null);
        f.Model.Selected = f.Model.Chats.Single(c => c.Id == "a");
        f.Settle();
        f.AssertIcon("b", "Planning mode");
        f.Session.Push("b", "autonomous");
        await f.Until(() => f.Mode("b") == ChatMode.Autonomous);
        f.AssertIcon("b", "Autonomous mode");
        f.Session.Push("b", "");
        await f.Until(() => f.Mode("b") == ChatMode.Default);
        f.AssertIcon("b", null);
    }

    [AvaloniaFact]
    public async Task OnlyAnAcceptedChangeShowsAndItSurvivesASwitchAway()
    {
        await using var f = await Fixture.StartAsync(new("a"));
        await f.Until(() => f.Session.Reads.Contains("a"));
        f.Session.Accept = false;
        await f.Model.SetProfileAsync("plan");
        f.Settle();
        f.AssertIcon("a", null);

        f.Session.Accept = true;
        f.Session.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = f.Model.SetProfileAsync("plan");
        f.Settle();
        f.AssertIcon("a", null); // not yet confirmed
        f.Model.Selected = f.Model.Chats.Single(c => c.Id == "c");
        f.Session.Gate.SetResult();
        await pending;
        await f.Until(() => f.Mode("a") == ChatMode.Planning);
        f.AssertIcon("a", "Planning mode");
        // A pinned session cannot vouch for chats it does not own.
        Assert.All(f.Session.Reads, id => Assert.Equal("a", id));
    }

    [AvaloniaFact]
    public async Task ARetainedBackgroundOwnerKeepsReportingItsOwnChat()
    {
        await using var f = await Fixture.StartAsync(new("a") { Profiles = { ["a"] = "plan" } });
        await f.Until(() => f.Mode("a") == ChatMode.Planning);
        using var next = new Session("e") { Profiles = { ["e"] = "autonomous" } };
        f.Model.AcquireChat = _ => Task.FromResult<IAgentSession>(next);
        f.Model.AdoptChat = _ => { };
        Assert.True(await f.Model.StartChat());
        await f.Until(() => f.Mode("e") == ChatMode.Autonomous);
        Assert.Equal("e", f.Model.Selected?.Id);
        Assert.Equal(ChatMode.Planning, f.Mode("a"));

        f.Session.Push("a", "autonomous"); // the first owner is now in the background
        await f.Until(() => f.Mode("a") == ChatMode.Autonomous);
        f.AssertIcon("a", "Autonomous mode");
        Assert.All(next.Reads, id => Assert.Equal("e", id));
    }

    [AvaloniaFact]
    public async Task AnOlderReadCannotReplaceANewerChange()
    {
        var session = new Session(null) { ReadGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var f = await Fixture.StartAsync(session);
        await f.Until(() => session.Reads.Contains("a"));
        session.Push("a", "plan");
        await f.Until(() => f.Mode("a") == ChatMode.Planning);
        session.Profiles["a"] = "plan";
        session.ReadGate.SetResult(); // the held reads answer with the old default mode
        await f.Until(() => session.Answered >= 4);
        f.AssertIcon("a", "Planning mode");
    }

    [AvaloniaFact]
    public async Task LostSubscriptionReconnectsAndReadsCurrentModes()
    {
        await using var f = await Fixture.StartAsync(new(null) { Profiles = { ["a"] = "plan" } });
        await f.Until(() => f.Mode("a") == ChatMode.Planning);
        f.Session.Profiles["a"] = "autonomous";
        f.Session.Drop();
        await f.Until(() => f.Mode("a") == ChatMode.Autonomous);
        Assert.Equal(2, f.Session.Subscriptions);
    }

    [AvaloniaFact]
    public async Task UnopenedChatsShowTheModeInTheChatList()
    {
        // Pinned to "a", so no other chat's mode can be read or followed.
        await using var f = await Fixture.StartAsync(new("a") { Listed = { ["b"] = "autonomous", ["c"] = "plan", ["d"] = "custom" } });
        await f.Until(() => f.Session.Answered > 0);
        f.AssertIcon("a", null);
        f.AssertIcon("b", "Autonomous mode");
        f.AssertIcon("c", "Planning mode");
        f.AssertIcon("d", null);
        Assert.Equal(f.Left(f.Title("a")), f.Left(f.Title("d")), 1);
        Assert.Equal(f.Left(f.Title("a")), f.Left(f.Title("b")), 1);
        Assert.Equal(f.Right(f.Icon("b")), f.Right(f.Icon("c")), 1);

        f.Session.Listed.Remove("b"); // the run ended in another client
        f.Session.Listed["d"] = "autonomous";
        await f.Model.RefreshMetadataAsync();
        f.AssertIcon("b", null);
        f.AssertIcon("d", "Autonomous mode");

        f.Session.Listed.Clear(); // as from an agent that does not report modes
        await f.Model.RefreshMetadataAsync();
        foreach (var id in new[] { "a", "b", "c", "d" }) f.AssertIcon(id, null);
        Assert.All(f.Session.Reads, id => Assert.Equal("a", id));
        Assert.Equal("a", f.Model.Selected?.Id);
    }

    [AvaloniaFact]
    public async Task ALiveModeOutranksTheChatList()
    {
        await using var f = await Fixture.StartAsync(new(null) { Listed = { ["a"] = "autonomous" } });
        await f.Until(() => f.Session.Answered >= 4 && f.Mode("a") == ChatMode.Default); // the live read says default
        f.Session.Push("b", "plan");
        await f.Until(() => f.Mode("b") == ChatMode.Planning);
        f.Session.Listed["b"] = "autonomous";
        await f.Model.RefreshMetadataAsync();
        f.AssertIcon("a", null);
        f.AssertIcon("b", "Planning mode");
    }

    [AvaloniaFact]
    public async Task AListRequestedBeforeALiveChangeCannotRevertIt()
    {
        await using var f = await Fixture.StartAsync(new(null) { Listed = { ["a"] = "autonomous" }, Profiles = { ["a"] = "autonomous" } });
        await f.Until(() => f.Session.Answered >= 4);
        f.Session.ListGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = f.Model.RefreshMetadataAsync(); // holds the old list
        f.Session.Push("a", "");
        await f.Until(() => f.Mode("a") == ChatMode.Default);
        f.Session.ListGate.SetResult();
        await refresh;
        f.AssertIcon("a", null);

        // Without the live feed the list is all there is, and the old one must not have been kept.
        f.Session.Deny();
        await f.Until(() => f.Session.Denied);
        f.AssertIcon("a", null);
    }

    [AvaloniaFact]
    public async Task IconColorsFollowTheThemeAndClickingItOpensTheChat()
    {
        await using var f = await Fixture.StartAsync(new(null) { Profiles = { ["a"] = "plan", ["b"] = "autonomous" } });
        await f.Until(() => f.Mode("a") == ChatMode.Planning && f.Mode("b") == ChatMode.Autonomous);
        // Every palette, switched live: planning paints the named Cyan, autonomous the named Lime.
        var seen = new HashSet<(Color?, Color?)>();
        foreach (var name in Palette.Names.Append("daylight").Append(Palette.Names[0]))
        {
            Palette.Apply(f.Window, name);
            f.Settle();
            Assert.Equal(f.Named("Cyan"), f.Icon("a").Ink);
            Assert.Equal(f.Named("Lime"), f.Icon("b").Ink);
            Assert.NotEqual(f.Named("Orange"), f.Icon("b").Ink);
            seen.Add((f.Icon("a").Ink, f.Icon("b").Ink));
        }
        Assert.True(seen.Count > 1, "the icon ignored theme changes");
        // Rendered pixels: each icon paints its named ink, in dark and light palettes.
        foreach (var name in new[] { Palette.Names[0], "daylight" })
        {
            Palette.Apply(f.Window, name);
            f.Settle();
            Assert.True(f.Nearest(f.Icon("a"), f.Named("Cyan")!.Value) < 24, $"{name}: no Cyan checklist pixel");
            Assert.True(f.Nearest(f.Icon("b"), f.Named("Lime")!.Value) < 24, $"{name}: no Lime infinity pixel");
            // The infinity is an outline: its two lobe centers stay unpainted.
            Assert.True(f.Nearest(f.Icon("b"), f.Named("Lime")!.Value, lobes: true) > 60, $"{name}: infinity lobes are filled");
        }
        Palette.Apply(f.Window, Palette.Names[0]);
        f.Settle();

        // Hovering reveals the row actions, and the icon moves in beside them; click where it settles.
        f.Window.MouseMove(f.Icon("b").TranslatePoint(new Point(6, 6), f.Window)!.Value);
        f.Settle();
        var center = f.Icon("b").TranslatePoint(new Point(6, 6), f.Window)!.Value;
        f.Window.MouseMove(center);
        f.Settle();
        f.Window.MouseDown(center, MouseButton.Left);
        f.Window.MouseUp(center, MouseButton.Left);
        f.Settle();
        Assert.Equal("b", f.Model.Selected?.Id);
        f.AssertIcon("b", "Autonomous mode");
    }

    private sealed class Fixture(Session session, WorkspaceViewModel model, MainWindow window) : IAsyncDisposable
    {
        public CancellationTokenSource Deadline { get; private init; } = null!;
        public Session Session => session;
        public WorkspaceViewModel Model => model;
        public MainWindow Window => window;

        public static async Task<Fixture> StartAsync(Session session)
        {
            var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var model = new WorkspaceViewModel { ModeRetryDelay = (_, token) => Task.Delay(1, token) };
            await model.LoadAsync(session, "test", deadline.Token);
            // Groups start folded, and folded chats have no rows.
            foreach (var header in model.Sidebar.Where(e => e.ProjectHeader && e.Collapsed).ToArray()) header.ToggleFold();
            var window = new MainWindow { Width = 1200, Height = 800, DataContext = model };
            window.Show();
            var fixture = new Fixture(session, model, window) { Deadline = deadline };
            fixture.Settle();
            return fixture;
        }

        public ChatMode Mode(string id) => model.ChatModeOf(id);
        public Border Row(string id) => window.GetVisualDescendants().OfType<Border>().First(b => b.IsEffectivelyVisible &&
            b.Classes.Contains("chat-row") && b.DataContext is SidebarEntry e && e.Chat?.Id == id);
        public Button Open(string id) => Row(id).GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ChatOpen");
        public SidebarModeIcon Icon(string id) => Row(id).GetVisualDescendants().OfType<SidebarModeIcon>().Single();
        public TextBlock Title(string id) => Row(id).GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("chat-title"));
        public double Left(Visual visual) => visual.TranslatePoint(default, window)!.Value.X;
        public double Right(Visual visual) => Left(visual) + visual.Bounds.Width;

        // Smallest RGB distance to `ink` among the icon's rendered pixels (or only its lobe centers).
        public int Nearest(Control icon, Color ink, bool lobes = false)
        {
            Settle();
            using var frame = window.CaptureRenderedFrame()!;
            using var buffer = frame.Lock();
            var bgra = buffer.Format == Avalonia.Platform.PixelFormat.Bgra8888;
            var data = new byte[buffer.RowBytes * buffer.Size.Height];
            System.Runtime.InteropServices.Marshal.Copy(buffer.Address, data, 0, data.Length);
            var scale = buffer.Size.Width / frame.Size.Width;
            var origin = icon.TranslatePoint(default, window)!.Value;
            Point[] points = lobes ? [new(3, 6), new(9, 6)]
                : [.. Enumerable.Range(0, 48).SelectMany(y => Enumerable.Range(0, 48).Select(x => new Point(x / 4.0, y / 4.0)))];
            var best = int.MaxValue;
            foreach (var p in points)
            {
                var i = (int)((origin.Y + p.Y) * scale) * buffer.RowBytes + (int)((origin.X + p.X) * scale) * 4;
                var (r, g, b) = bgra ? (data[i + 2], data[i + 1], data[i]) : (data[i], data[i + 1], data[i + 2]);
                best = Math.Min(best, Math.Abs(r - ink.R) + Math.Abs(g - ink.G) + Math.Abs(b - ink.B));
            }
            return best;
        }
        public Color? Named(string key) =>
            window.TryFindResource(key, window.ActualThemeVariant, out var value) && value is ISolidColorBrush b ? b.Color : null;

        public void AssertIcon(string id, string? name)
        {
            Settle();
            var icon = Icon(id);
            Assert.Equal(name != null, icon.IsEffectivelyVisible);
            Assert.Equal(name, AutomationProperties.GetName(icon));
            Assert.Equal(name, ToolTip.GetTip(Open(id)));
            Assert.Equal(name ?? "", AutomationProperties.GetHelpText(Open(id)) ?? "");
            Assert.Equal(session.Titles.GetValueOrDefault(id, "Chat " + id), AutomationProperties.GetName(Open(id)));
        }

        public void Settle()
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }

        public async Task Until(Func<bool> condition)
        {
            for (var i = 0; i < 250 && !condition(); i++)
            {
                await Task.Delay(20, Deadline.Token);
                Settle();
            }
            Assert.True(condition());
            Settle();
        }

        public async ValueTask DisposeAsync()
        {
            await Deadline.CancelAsync();
            window.Close();
            Settle();
        }
    }

    private sealed class Session(string? pin) : IAgentSession, ITurnSession, IChatModeFeed
    {
        private Channel<(string, string)> changes = Channel.CreateUnbounded<(string, string)>();
        public Dictionary<string, string> Profiles { get; } = [];
        public Dictionary<string, string> Listed { get; } = []; // modes in the chat list
        public Dictionary<string, string> Titles { get; } = [];
        public TaskCompletionSource? ListGate { get; set; }
        public bool Denied { get; private set; }
        public List<string> Reads { get; } = [];
        public Dictionary<string, Channel<Wire.StreamProcessResponse>> Turns { get; } = [];
        public TaskCompletionSource? ReadGate { get; init; }
        public TaskCompletionSource? Gate { get; set; }
        public bool Accept { get; set; } = true;
        public int Subscriptions { get; private set; }
        public int Answered { get; private set; }
        public string? PinnedConversation => pin;

        public void Push(string chat, string profile) => changes.Writer.TryWrite((chat, profile));
        public void Drop()
        {
            var old = changes;
            changes = Channel.CreateUnbounded<(string, string)>();
            old.Writer.Complete(new IOException("lost"));
        }

        public void Deny() => changes.Writer.Complete(new Grpc.Core.RpcException(new(Grpc.Core.StatusCode.PermissionDenied, "")));

        public async Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token)
        {
            ChatSummary[] chats = [.. new[] { "a", "b", "c", "d" }.Select(id =>
                new ChatSummary(id, Titles.GetValueOrDefault(id, "Chat " + id), "", "", Profile: Listed.GetValueOrDefault(id, "")))];
            if (ListGate != null) await ListGate.Task.WaitAsync(token);
            return chats;
        }

        public async Task<SessionProfileState> ReadProfileAsync(string chat, CancellationToken token)
        {
            Reads.Add(chat);
            var value = Profiles.GetValueOrDefault(chat, "");
            if (ReadGate != null) await ReadGate.Task.WaitAsync(token);
            Answered++;
            return new(value, ["autonomous", "plan"]);
        }

        public async Task<bool> SetProfileAsync(string chat, string name, CancellationToken token)
        {
            if (Gate != null) await Gate.Task.WaitAsync(token);
            if (Accept) Profiles[chat] = name == "default" ? "" : name;
            return Accept;
        }

        public async IAsyncEnumerable<string> ProfileChanges(string chat, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            yield break;
        }

        public async IAsyncEnumerable<(string Chat, string Profile)> ModeChanges([EnumeratorCancellation] CancellationToken token)
        {
            Subscriptions++;
            var source = changes;
            yield return ("", "");
            try
            {
                await foreach (var change in source.Reader.ReadAllAsync(token)) yield return change;
            }
            finally { Denied = source.Reader.Completion.Exception?.InnerException is Grpc.Core.RpcException; }
        }

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public async IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            var stream = Turns[id] = Channel.CreateUnbounded<Wire.StreamProcessResponse>();
            await foreach (var message in stream.Reader.ReadAllAsync(token)) yield return message;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
