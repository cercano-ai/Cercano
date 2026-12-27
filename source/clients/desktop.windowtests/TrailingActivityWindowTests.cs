using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Terminal trailing working line under the main chat tail, in a real MainWindow
// (chat_view.go IsBetweenPhases/renderTrailingActivity).
public sealed class TrailingActivityWindowTests
{
    private static readonly DateTimeOffset Epoch = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_004_000);

    [AvaloniaFact]
    public async Task IdleChatHasNoTrailerAndNoTimer()
    {
        using var fixture = await Open();
        var trailer = Trailer(fixture.Window);
        Assert.Null(fixture.Model.Transcript.Activity);
        Assert.False(trailer.Shown);
        Assert.False(trailer.TickerRunning);
        Assert.False(trailer.WakePending);
        Assert.Null(trailer.GetVisualParent());
        await Pump(200);
        Assert.Equal(0, trailer.Ticks);
    }

    [AvaloniaFact]
    public async Task InitialWaitAnimatesAt50MsWithRealDataOnly()
    {
        using var fixture = await Open();
        var trailer = Trailer(fixture.Window);
        var send = Start(fixture);
        try
        {
            await Until(() => trailer.Shown && trailer.LastFrame != null);
            Assert.True(trailer.TickerRunning);
            Assert.Equal(TimeSpan.FromMilliseconds(50), TurnActivity.TickInterval);
            Assert.Equal(TrailingActivityView.LineHeight, trailer.Bounds.Height);
            Assert.Equal("thinking · 0s", trailer.LastFrame!.Value.Line); // no tokens or model yet
            Assert.Equal("▌", trailer.LastFrame.Value.Glyph);

            // The 50 ms ticker repaints; the wall clock picks the 100 ms frame.
            fixture.Clock.Now = Epoch.AddMilliseconds(300);
            var ticks = trailer.Ticks;
            await Until(() => trailer.Ticks >= ticks + 3 && trailer.LastFrame?.Glyph == "▝");

            await fixture.Session.Push(new() { RouteSelected = new() { Model = "gpt-6.3-astra", IsCloud = true } });
            for (var i = 0; i < 4; i++)
                await fixture.Session.Push(new() { ToolUseStart = new() { ToolName = "grep", ToolUseId = $"t{i}" } });
            await Until(() => !trailer.Shown && !trailer.TickerRunning); // running tools hide it, ticker stops
            for (var i = 0; i < 4; i++)
                await fixture.Session.Push(new() { ToolExecComplete = new() { ToolUseId = $"t{i}", Summary = "ok" } });
            fixture.Clock.Now = Epoch.AddSeconds(26.4);
            await Until(() => trailer.LastFrame?.Line == "completed 4/4 tools · 26s · gpt-6.3-astra (cloud)");
            Assert.True(trailer.TickerRunning);
        }
        finally { await End(fixture, send); }
        Assert.False(trailer.Shown);
        Assert.False(trailer.TickerRunning);
        Assert.False(trailer.WakePending);
        Assert.Null(trailer.GetVisualParent());
        Assert.Null(fixture.Model.Transcript.Activity);
    }

    [AvaloniaFact]
    public async Task StreamingTextHidesUntil500MsQuiet()
    {
        using var fixture = await Open();
        var trailer = Trailer(fixture.Window);
        var send = Start(fixture);
        try
        {
            await Until(() => trailer.Shown);
            await fixture.Session.Push(new() { TokenDelta = new() { Content = "Hello" } });
            await Until(() => !trailer.Shown);
            Assert.False(trailer.TickerRunning); // no animation timer during active text
            Assert.True(trailer.WakePending);   // only a one-shot for the quiet threshold
            Assert.Equal(TrailingActivityView.LineHeight, trailer.Bounds.Height); // reserved: no row shift

            fixture.Clock.Now = Epoch.AddMilliseconds(499);
            trailer.Evaluate();
            Assert.False(trailer.Shown);
            fixture.Clock.Now = Epoch.AddMilliseconds(500);
            await Until(() => trailer.Shown, 60); // the real wake timer re-evaluates
            await Until(() => trailer.LastFrame?.Line == "writing · 0s · 1 tok↑");
            Assert.True(trailer.TickerRunning);
            Assert.False(trailer.WakePending);

            await fixture.Session.Push(new() { TokenDelta = new() { Content = " world" } });
            await Until(() => !trailer.Shown && !trailer.TickerRunning);
        }
        finally { await End(fixture, send); }
    }

    [AvaloniaFact]
    public async Task StopEndsTheAnimation()
    {
        using var fixture = await Open();
        var trailer = Trailer(fixture.Window);
        var send = Start(fixture);
        await Until(() => trailer.TickerRunning);
        fixture.Model.Stop();
        await send.WaitAsync(TimeSpan.FromSeconds(3));
        await Until(() => !trailer.Shown && !trailer.TickerRunning && !trailer.WakePending);
        fixture.Window.UpdateLayout();
        Assert.Null(trailer.GetVisualParent()); // detached: no reserved line, no timers
    }

    [AvaloniaFact]
    public async Task HiddenPaneAndChatSwitchStopTheTicker()
    {
        using var fixture = await Open();
        var send = Start(fixture);
        try
        {
            var trailer = Trailer(fixture.Window);
            await Until(() => trailer.TickerRunning);
            var pane = fixture.Window.FindControl<Grid>("MainTranscriptPane")!;
            pane.IsVisible = false; // what MainVisible does when a task tab is opened
            await Until(() => !trailer.TickerRunning && !trailer.Shown);
            pane.IsVisible = true;
            await Until(() => trailer.TickerRunning);

            var rows = fixture.Model.Transcript;
            var chat = fixture.Model.Selected!;
            fixture.Model.NewChat();
            fixture.Window.UpdateLayout();
            await Until(() => !ReferenceEquals(fixture.Model.Transcript, rows));
            var other = Trailer(fixture.Window);
            Assert.Null(other.Activity);
            await Until(() => !trailer.TickerRunning && !other.TickerRunning);
            await Pump(150);
            Assert.False(other.Shown);

            fixture.Model.Selected = chat;
            fixture.Window.UpdateLayout();
            await Until(() => Trailer(fixture.Window).TickerRunning);
        }
        finally { await End(fixture, send); }
    }

    [AvaloniaFact]
    public async Task ScrolledAwayTranscriptKeepsAnchorAndTrailerIsInert()
    {
        using var fixture = await Open();
        var rows = fixture.Model.Transcript;
        for (var i = 0; i < 60; i++) rows.Append(new TranscriptRow($"r{i}", TranscriptKind.Info, $"line {i}"));
        fixture.Window.UpdateLayout();
        var control = Control(fixture.Window);
        control.ScrollToRow(5);
        fixture.Window.UpdateLayout();
        var anchor = control.Anchor;
        var offset = control.Offset;
        var views = control.ViewsCreated;

        var send = Start(fixture);
        try
        {
            var trailer = control.Trailer;
            await Until(() => trailer.TickerRunning);
            var measures = control.RowMeasures;
            await Pump(250); // several ticks
            fixture.Window.UpdateLayout();
            Assert.False(control.Following);
            Assert.Equal(anchor, control.Anchor);
            Assert.Equal(offset, control.Offset);
            Assert.Equal(measures, control.RowMeasures); // ticks repaint only the trailer
            Assert.Equal(0, trailer.Bounds.Height);       // tail off-screen: not placed
            Assert.False(trailer.IsHitTestVisible);
            Assert.False(trailer.Focusable);
            Assert.True(control.ViewsCreated >= views);
        }
        finally { await End(fixture, send); }
    }

    [AvaloniaFact]
    public async Task TrailerColorsFollowTheTheme()
    {
        using var fixture = await Open();
        var trailer = Trailer(fixture.Window);
        var send = Start(fixture);
        try
        {
            Palette.Apply(fixture.Window, "phosphor");
            await Until(() => trailer.LastFrame != null);
            fixture.Window.UpdateLayout();
            trailer.InvalidateVisual();
            await Until(() => trailer.LastFrame is { } f && f.LineColors.Contains(Color.Parse("#7cff4d")));
            var roles = ThemeRoles.Builtin("phosphor");
            var frame = trailer.LastFrame!.Value;
            var pulse = TurnActivity.PulseAt(fixture.Clock.Now);
            Assert.Equal(TurnActivity.SpinnerColorAt(Color.Parse(roles["spinner_base"]), Color.Parse(roles["spinner_peak"]), pulse),
                frame.GlyphColor);

            Palette.Apply(fixture.Window, "daylight");
            trailer.InvalidateVisual();
            await Until(() => trailer.LastFrame is { } f && f.LineColors.Contains(Color.Parse("#1e7a3c")));
        }
        finally { await End(fixture, send); }
    }

    private static TranscriptControl Control(MainWindow window) =>
        (TranscriptControl)window.FindControl<HistoryView>("MainHistory")!.Content!;

    private static TrailingActivityView Trailer(MainWindow window) => Control(window).Trailer;

    private static Task Start(Fixture fixture)
    {
        fixture.Model.Draft = "go";
        var send = fixture.Model.Send();
        fixture.Window.UpdateLayout();
        return send;
    }

    private static async Task End(Fixture fixture, Task send)
    {
        fixture.Session.Complete();
        await send.WaitAsync(TimeSpan.FromSeconds(3));
        Dispatcher.UIThread.RunJobs();
        fixture.Window.UpdateLayout();
    }

    private static async Task Pump(int ms)
    {
        for (var waited = 0; waited < ms; waited += 10)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task Until(Func<bool> done, int attempts = 150)
    {
        for (var i = 0; i < attempts && !done(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(done());
    }

    private static async Task<Fixture> Open()
    {
        var clock = new ManualClock { Now = Epoch };
        var session = new ScriptedSession();
        var model = new WorkspaceViewModel { TurnClock = clock.Read };
        await model.LoadAsync(session, "test", default);
        var window = new MainWindow { DataContext = model };
        window.Show();
        window.UpdateLayout();
        return new Fixture(session, model, window, clock);
    }

    private sealed class ManualClock
    {
        public DateTimeOffset Now { get; set; }
        public DateTimeOffset Read() => Now;
    }

    private sealed class Fixture(ScriptedSession session, WorkspaceViewModel model, MainWindow window, ManualClock clock)
        : IDisposable
    {
        public ScriptedSession Session => session;
        public WorkspaceViewModel Model => model;
        public MainWindow Window => window;
        public ManualClock Clock => clock;
        public void Dispose() { session.Complete(); window.Close(); }
    }

    // Unpinned: the first send creates the chat; the reply yields what the test pushes.
    private sealed class ScriptedSession : IAgentSession, ITurnSession
    {
        private readonly Channel<Agent.StreamProcessResponse> channel = Channel.CreateUnbounded<Agent.StreamProcessResponse>();
        public string? PinnedConversation => null;
        public ValueTask Push(Agent.StreamProcessResponse message) => channel.Writer.WriteAsync(message);
        public void Complete() => channel.Writer.TryComplete();

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var message in channel.Reader.ReadAllAsync(token)) yield return message;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }
}
