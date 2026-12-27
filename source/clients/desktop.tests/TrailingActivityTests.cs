using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Avalonia.Media;
using Xunit;

namespace Cercano.Desktop.Tests;

// Parity with the terminal trailing working line (cli/internal/ui chat_view.go
// IsBetweenPhases/renderTrailingActivity, turnstatus.go, model.go spinner/sweep).
public sealed class TrailingActivityTests
{
    private static readonly DateTimeOffset Epoch = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_004_000); // multiple of 100, 800 and 1500 ms

    [Fact]
    public void SpinnerRotatesEightBlockFramesAt100Ms()
    {
        Assert.Equal("▌▘▀▝▐▗▄▖", TurnActivity.Frames);
        var frames = Enumerable.Range(0, 9).Select(i => TurnActivity.GlyphAt(Epoch.AddMilliseconds(i * 100))).ToList();
        Assert.Equal(["▌", "▘", "▀", "▝", "▐", "▗", "▄", "▖", "▌"], frames);
        // Wall-clock frame: anywhere inside a 100 ms slot is the same glyph.
        Assert.Equal(TurnActivity.GlyphAt(Epoch), TurnActivity.GlyphAt(Epoch.AddMilliseconds(99)));
        Assert.Equal(TimeSpan.FromMilliseconds(50), TurnActivity.TickInterval);
        Assert.Equal(TimeSpan.FromMilliseconds(500), TurnActivity.StaleStream);
    }

    [Fact]
    public void PulseAndSweepShareA1500MsCycle()
    {
        Assert.Equal(0.5, TurnActivity.PulseAt(Epoch), 6); // phase 0 (epoch ms is a multiple of 1500)
        Assert.Equal(1.0, TurnActivity.PulseAt(Epoch.AddMilliseconds(375)), 6);
        Assert.Equal(0.0, TurnActivity.PulseAt(Epoch.AddMilliseconds(1125)), 6);
        Assert.Equal(TurnActivity.PulseAt(Epoch.AddMilliseconds(200)), TurnActivity.PulseAt(Epoch.AddMilliseconds(1700)), 9);
        Assert.Equal(-4, TurnActivity.SweepPosAt(Epoch, 10), 6);
        Assert.Equal(5, TurnActivity.SweepPosAt(Epoch.AddMilliseconds(750), 10), 6);
    }

    [Fact]
    public void SweepColorsMatchCliLerp()
    {
        var @base = Color.Parse("#bdf000");
        var peak = Color.Parse("#ffffff");
        Assert.Equal(@base, TurnActivity.ActivityColorAt(@base, peak, 0, 4));
        Assert.Equal(peak, TurnActivity.ActivityColorAt(@base, peak, 4, 4));
        Assert.Equal(TurnActivity.Lerp(@base, peak, 0.5), TurnActivity.ActivityColorAt(@base, peak, 6, 4));
        Assert.Equal(Color.FromRgb(0xde, 0xf7, 0x7f), TurnActivity.Lerp(@base, peak, 0.5)); // truncating like Go
        Assert.Equal(peak, TurnActivity.SpinnerColorAt(@base, peak, 2)); // clamped
    }

    [Fact]
    public void StatusLineShowsOnlyKnownParts()
    {
        Assert.Equal("completed 4/4 tools · 26s · 21 tok↑ · gpt-6.3-astra (cloud)",
            TurnActivity.StatusLine("completed 4/4 tools", TimeSpan.FromSeconds(26.9), 21, "gpt-6.3-astra", true));
        Assert.Equal("thinking · 0s", TurnActivity.StatusLine("thinking", TimeSpan.FromMilliseconds(400), 0, "", false));
        Assert.Equal("writing · 2m05s · 3 tok↑ · qwen (local)",
            TurnActivity.StatusLine("writing", TimeSpan.FromSeconds(125), 3, "qwen", false));
        Assert.Equal("running read_file (tool 2, 1 done)", TurnActivity.ToolProgress(" read_file ", 2, 1));
        Assert.Equal("running tool", TurnActivity.ToolProgress("", 0, 0));
    }

    [Fact]
    public void CountersFollowTheStreamLikeTheTerminal()
    {
        var clock = new ManualClock(Epoch);
        var activity = new TurnActivity(clock.Read);
        Assert.Equal("thinking · 0s", activity.StatusLine(clock.Now));
        activity.Observe(new() { RouteSelected = new() { Model = "gpt-6.3-astra", IsCloud = true } });
        activity.Observe(new() { Progress = new() });
        Assert.Equal("routing", activity.Activity);
        for (var i = 0; i < 4; i++)
            activity.Observe(new() { ToolUseStart = new() { ToolName = "grep", ToolUseId = $"t{i}" } });
        Assert.Equal("running grep (tool 4, 0 done)", activity.Activity);
        for (var i = 0; i < 5; i++) activity.Observe(new() { ToolExecComplete = new() { ToolUseId = $"t{i}" } });
        Assert.Equal("completed 4/4 tools", activity.Activity); // done is capped at started
        activity.Observe(new() { TokenDelta = new() { Content = "" } }); // empty deltas are not tokens
        Assert.Equal(0, activity.TokOut);
        clock.Now = Epoch.AddSeconds(26.5);
        Assert.Equal("completed 4/4 tools · 26s · gpt-6.3-astra (cloud)", activity.StatusLine(clock.Now));
        activity.Observe(new() { TokenDelta = new() { Content = "hi" } });
        Assert.Equal("writing · 26s · 1 tok↑ · gpt-6.3-astra (cloud)", activity.StatusLine(clock.Now));
    }

    [Fact]
    public void BetweenPhasesFollowsWaitTextToolsAndEnd()
    {
        var clock = new ManualClock(Epoch);
        var activity = new TurnActivity(clock.Read);
        var changes = 0;
        activity.Changed += () => changes++;
        Assert.True(activity.IsBetweenPhases(clock.Now)); // initial wait
        Assert.Null(activity.QuietWake(clock.Now));

        activity.Observe(new() { TokenDelta = new() { Content = "a" } });
        activity.Sync(0, streamingText: true, active: true);
        Assert.False(activity.IsBetweenPhases(clock.Now)); // active text hides it
        Assert.Equal(TimeSpan.FromMilliseconds(500), activity.QuietWake(clock.Now));
        clock.Now = Epoch.AddMilliseconds(499);
        Assert.False(activity.IsBetweenPhases(clock.Now));
        Assert.Equal(TimeSpan.FromMilliseconds(1), activity.QuietWake(clock.Now));
        clock.Now = Epoch.AddMilliseconds(500);
        Assert.True(activity.IsBetweenPhases(clock.Now)); // 500 ms quiet
        Assert.Null(activity.QuietWake(clock.Now));

        activity.Observe(new() { ToolUseStart = new() { ToolName = "grep", ToolUseId = "t" } });
        activity.Sync(1, streamingText: false, active: true);
        clock.Now = Epoch.AddSeconds(5);
        Assert.False(activity.IsBetweenPhases(clock.Now)); // running tool hides it
        Assert.Null(activity.QuietWake(clock.Now));
        activity.Observe(new() { ToolExecComplete = new() { ToolUseId = "t" } });
        activity.Sync(0, streamingText: false, active: true);
        Assert.True(activity.IsBetweenPhases(clock.Now)); // between tool and next phase

        var before = changes;
        activity.Sync(0, streamingText: false, active: true);
        Assert.Equal(before, changes); // no-op syncs do not repaint
        activity.End();
        Assert.False(activity.IsBetweenPhases(clock.Now));
        Assert.True(changes > before);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("stop")]
    [InlineData("error")]
    public async Task TurnOwnsTheActivityUntilItEnds(string ending)
    {
        using var session = new ScriptedSession();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "test", default);
        await vm.HistoryLoaded;
        var rows = vm.Transcript;
        Assert.Null(rows.Activity);
        vm.Draft = "go";
        var send = vm.Send();
        var activity = Assert.IsType<TurnActivity>(rows.Activity);
        Assert.True(activity.Active);
        await session.Push(new() { RouteSelected = new() { Model = "m", IsCloud = false } });
        await Until(() => activity.Model == "m");

        switch (ending)
        {
            case "complete": session.Complete(); break;
            case "stop": vm.Stop(); break;
            default: session.Complete(new InvalidOperationException("boom")); break;
        }
        await send.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(activity.Active);
        Assert.Null(rows.Activity);
    }

    [Fact]
    public async Task ActivityStaysWithItsChatAcrossSwitches()
    {
        using var session = new ScriptedSession { Pinned = null };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "test", default);
        vm.Draft = "go";
        var send = vm.Send();
        var chat = Assert.Single(vm.Chats);
        var rows = vm.Transcript;
        var activity = rows.Activity;
        Assert.NotNull(activity);

        vm.NewChat();
        Assert.NotSame(rows, vm.Transcript);
        Assert.Null(vm.Transcript.Activity); // the other chat never shows this turn
        vm.Selected = chat;
        Assert.Same(activity, vm.Transcript.Activity);
        session.Complete();
        await send.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Null(vm.Transcript.Activity);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 150 && !done(); i++) await Task.Delay(20);
        Assert.True(done());
    }

    internal sealed class ManualClock(DateTimeOffset now)
    {
        public DateTimeOffset Now { get; set; } = now;
        public DateTimeOffset Read() => Now;
    }

    // Own pinned chat; the reply yields whatever the test pushes until completed.
    internal sealed class ScriptedSession : IAgentSession, ITurnSession
    {
        private Channel<Agent.StreamProcessResponse> channel = Channel.CreateUnbounded<Agent.StreamProcessResponse>();
        public string? Pinned { get; init; } = "mine";
        public string? PinnedConversation => Pinned;
        public ValueTask Push(Agent.StreamProcessResponse message) => channel.Writer.WriteAsync(message);
        public void Complete(Exception? error = null) => channel.Writer.TryComplete(error);

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(Pinned == null ? [] : [new("mine", "Own", "", "")]);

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
