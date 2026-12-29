using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.WindowTests;

public sealed class SidebarActivityWindowTests
{
    [AvaloniaFact]
    public async Task TwoWorkingChatsKeepIndependentIndicatorsThroughCompletionAndStop()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var session = new ScriptedSession();
        // This clock also stamps sidebar recency, so start inside the current page's cutoff.
        var now = DateTimeOffset.UtcNow;
        var model = new WorkspaceViewModel { TurnClock = () => now };
        await model.LoadAsync(session, "test", deadline.Token);
        var window = new MainWindow { DataContext = model };
        window.Show();
        Task first = Task.CompletedTask, second = Task.CompletedTask;
        try
        {
            model.Draft = "First chat";
            first = model.Send();
            var a = model.Selected!;
            var firstRows = model.Transcript;
            model.NewChat();
            model.Draft = "Second chat";
            second = model.Send();
            var b = model.Selected!;
            Settle(window);

            Assert.NotEqual(a.Id, b.Id);
            Assert.Equal(b.Id, model.Selected?.Id);
            Assert.True(firstRows.Activity?.Active);
            Assert.True(model.Transcript.Activity?.Active);
            AssertWorking(window, a.Id, true);
            AssertWorking(window, b.Id, true);
            var aGlyph = Glyph(window, a.Id);
            var bGlyph = Glyph(window, b.Id);
            var heights = (Row(window, a.Id).Bounds.Height, Row(window, b.Id).Bounds.Height);
            Assert.False(aGlyph.IsHitTestVisible);
            Assert.False(aGlyph.Focusable);

            Palette.Apply(window, "daylight");
            var roles = ThemeRoles.Builtin("daylight");
            var spinnerBase = Color.Parse(roles["spinner_base"]);
            var spinnerPeak = Color.Parse(roles["spinner_peak"]);
            (string, Color) Frame() => (TurnActivity.GlyphAt(now),
                TurnActivity.SpinnerColorAt(spinnerBase, spinnerPeak, TurnActivity.PulseAt(now)));
            var initial = Frame();
            await Until(() => aGlyph.LastFrame == initial && bGlyph.LastFrame == initial, deadline.Token);
            now += TurnActivity.FrameInterval;
            var advanced = Frame();
            Assert.NotEqual(initial.Item1, advanced.Item1);
            await Until(() => aGlyph.LastFrame == advanced && bGlyph.LastFrame == advanced, deadline.Token);

            var list = window.FindControl<ListBox>("ChatList")!;
            list.IsVisible = false;
            Settle(window);
            Assert.False(aGlyph.TickerRunning);
            Assert.False(bGlyph.TickerRunning);
            list.IsVisible = true;
            Settle(window);
            AssertWorking(window, a.Id, true);
            AssertWorking(window, b.Id, true);

            session.Complete(a.Id);
            await first.WaitAsync(deadline.Token);
            Settle(window);
            Assert.Equal(b.Id, model.Selected?.Id);
            AssertWorking(window, a.Id, false);
            AssertWorking(window, b.Id, true);

            model.Stop();
            await second.WaitAsync(deadline.Token);
            Settle(window);
            AssertWorking(window, a.Id, false);
            AssertWorking(window, b.Id, false);
            Assert.Equal(heights, (Row(window, a.Id).Bounds.Height, Row(window, b.Id).Bounds.Height));
        }
        finally
        {
            await deadline.CancelAsync();
            try { await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3)); }
            finally { window.Close(); }
        }
    }

    private static Border Row(MainWindow window, string id) => Assert.Single(window.GetVisualDescendants().OfType<Border>(),
        b => b.IsEffectivelyVisible && b.Classes.Contains("chat-row") && b.DataContext is SidebarEntry e && e.Chat?.Id == id);

    private static SidebarWorkingGlyph Glyph(MainWindow window, string id) =>
        Assert.Single(Row(window, id).GetVisualDescendants().OfType<SidebarWorkingGlyph>());

    private static void AssertWorking(MainWindow window, string id, bool working)
    {
        var glyph = Glyph(window, id);
        Assert.Equal(working, glyph.IsEffectivelyVisible);
        Assert.Equal(working, glyph.TickerRunning);
        if (!working) Assert.Null(glyph.LastFrame);
        var row = Row(window, id);
        var button = Assert.Single(row.GetVisualDescendants().OfType<Button>(), b => b.Name == "ChatOpen");
        Assert.Equal(((SidebarEntry)row.DataContext!).Label, AutomationProperties.GetName(button));
        Assert.Equal(working ? "Working" : "", AutomationProperties.GetItemStatus(button) ?? "");
    }

    private static async Task Until(Func<bool> condition, CancellationToken token)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++)
            await Task.Delay(20, token);
        Assert.True(condition());
    }

    private static void Settle(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private sealed class ScriptedSession : IAgentSession, ITurnSession
    {
        private readonly Dictionary<string, Channel<Wire.StreamProcessResponse>> streams = new();
        public string? PinnedConversation => null;
        public void Complete(string id) => streams[id].Writer.Complete();

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public async IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            var stream = Channel.CreateUnbounded<Wire.StreamProcessResponse>();
            streams[id] = stream;
            await foreach (var message in stream.Reader.ReadAllAsync(token)) yield return message;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }
}
