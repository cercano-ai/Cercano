using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class ChatBannerWindowTests
{
    [AvaloniaFact]
    public async Task NewChatFirstSendKeepsTheSweepAndBannerOutOfFind()
    {
        using var session = new FixtureSession();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "synthetic", default);
        var window = new MainWindow { DataContext = vm, Width = 1440, Height = 720 };
        try
        {
            var history = History(window);
            var elapsed = TimeSpan.FromMilliseconds(700);
            history.BannerElapsed = () => elapsed;
            window.Show();
            Settle(window);
            var opening = Banner(window);
            Assert.Null(vm.Selected);
            Assert.Equal(0, Control(window).Shown.Count);
            Assert.Equal(0, opening.Bounds.Y);
            Assert.False(opening.Compact);
            Assert.False(opening.IsHitTestVisible);
            Assert.False(opening.Focusable);
            Assert.Equal(14, opening.Head);
            Assert.True(opening.TickerRunning);
            if (Environment.GetEnvironmentVariable("CERCANO_CAPTURE_CHAT_BANNER") == "1")
            {
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save("/tmp/cercano-chat-banner.png", PngBitmapEncoderOptions.Default);
            }

            elapsed = TimeSpan.FromMilliseconds(3100);
            vm.Draft = "Synthetic hello";
            await vm.Send();
            Settle(window);
            Assert.NotNull(vm.Selected);
            var banner = Banner(window);
            Assert.Equal(14, banner.Head);
            Assert.Equal(0, banner.Bounds.Y);
            Assert.Equal(1, Control(window).Shown.Count);
            Assert.True(Control(window).Following);
            if (!ReferenceEquals(opening, banner)) Assert.False(opening.TickerRunning);

            var shortcut = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
            window.KeyPressQwerty(PhysicalKey.F, shortcut);
            window.KeyReleaseQwerty(PhysicalKey.F, shortcut);
            window.FindControl<TextBox>("FindQuery")!.Text = ChatBanner.Tagline;
            Settle(window);
            Assert.Equal("No matches", window.FindControl<TextBlock>("FindCount")!.Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task SavedChatScrollsAndStopsTickingAcrossVisibilityAndChatSwitches()
    {
        using var session = new FixtureSession();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "synthetic", default);
        var saved = Assert.Single(vm.Chats);
        var window = new MainWindow { DataContext = vm, Width = 1440, Height = 720 };
        try
        {
            var elapsed = TimeSpan.FromMilliseconds(350);
            History(window).BannerElapsed = () => elapsed;
            window.Show();
            vm.Selected = saved;
            await vm.HistoryLoaded;
            Settle(window);
            var transcript = Control(window);
            var banner = Banner(window);
            Assert.Equal(61, transcript.Shown.Count);
            Assert.Equal("oldest", transcript.Shown[0].Id);
            Assert.True(transcript.Following);
            Assert.False(banner.TickerRunning);

            Scroll(window, 0);
            Assert.False(transcript.Following);
            Assert.Equal(0, banner.Bounds.Y);
            Assert.True(banner.TickerRunning);
            Assert.Equal(4, banner.Head);
            await Until(() => banner.Ticks > 0);
            var headerHeight = banner.Bounds.Height;
            Scroll(window, headerHeight / 2);
            Assert.Equal(-headerHeight / 2, banner.Bounds.Y);
            Assert.True(banner.TickerRunning);

            Scroll(window, headerHeight + 5);
            Assert.Equal(("oldest", 5d), transcript.Anchor);
            Assert.False(banner.TickerRunning);
            await AssertStopped(banner);

            elapsed = TimeSpan.FromMilliseconds(3100);
            Scroll(window, 0);
            Assert.True(banner.TickerRunning);
            Assert.Equal(14, banner.Head);
            await vm.TaskReader;
            Assert.Single(vm.TaskTabs).Open();
            await vm.ShowTaskMessages();
            Settle(window);
            Assert.Null(((TranscriptControl)window.FindControl<HistoryView>("TaskHistory")!.Content!).Banner);
            await AssertStopped(banner);
            vm.ShowMain();
            Settle(window);
            Assert.True(banner.TickerRunning);
            Assert.Equal(14, banner.Head);

            var help = window.FindControl<Panel>("HelpOverlay")!;
            help.IsVisible = true;
            Settle(window);
            await AssertStopped(banner);
            help.IsVisible = false;
            Settle(window);
            Assert.True(banner.TickerRunning);

            vm.PickProjectContext = () => Task.FromResult<Stream?>(new MemoryStream("Synthetic context"u8.ToArray()));
            vm.Draft = "/context";
            await vm.Send();
            Settle(window);
            Assert.True(vm.ShowingProjectContext);
            await AssertStopped(banner);
            vm.CloseProjectContext();
            Settle(window);
            Assert.True(banner.TickerRunning);
            Assert.Equal(0, transcript.Offset.Y);

            vm.Selected = null;
            Settle(window);
            Assert.NotSame(banner, Banner(window));
            await AssertStopped(banner);
            vm.Selected = saved;
            await vm.HistoryLoaded;
            Settle(window);
            Assert.Equal(0, Control(window).Offset.Y);
            Assert.Equal(0, Banner(window).Bounds.Y);
            Assert.True(Banner(window).TickerRunning);
            Assert.Equal(14, Banner(window).Head);
            var restored = Banner(window);
            window.Hide();
            Settle(window);
            await AssertStopped(restored);
            window.Show();
            Settle(window);
            Assert.True(restored.TickerRunning);
            window.Close();
            await AssertStopped(restored);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void NarrowWindowUsesTheStaticSingleLine()
    {
        var history = new MainChatHistoryView { DataContext = new TranscriptRows() };
        var window = new Window { Width = 340, Height = 260, Content = history };
        try
        {
            window.Show();
            Settle(window);
            var banner = Assert.Single(history.GetVisualDescendants().OfType<ChatBannerView>());
            Assert.True(banner.Compact);
            Assert.Equal(32, banner.Bounds.Height);
            Assert.False(banner.TickerRunning);
            window.Width = 720;
            Settle(window);
            Assert.False(banner.Compact);
            Assert.True(banner.TickerRunning);
        }
        finally { window.Close(); }
    }

    private static HistoryView History(MainWindow window) => window.FindControl<HistoryView>("MainHistory")!;
    private static TranscriptControl Control(MainWindow window) => Assert.IsType<TranscriptControl>(History(window).Content);
    private static ChatBannerView Banner(MainWindow window) => Assert.Single(History(window).GetVisualDescendants().OfType<ChatBannerView>());

    private static void Scroll(MainWindow window, double offset)
    {
        History(window).Offset = new Vector(0, offset);
        Settle(window);
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        if (window.IsVisible) window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task Until(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!predicate()) await Task.Delay(10, timeout.Token);
    }

    private static async Task AssertStopped(ChatBannerView banner)
    {
        Assert.False(banner.TickerRunning);
        var ticks = banner.Ticks;
        await Task.Delay(ChatBanner.TickInterval * 2);
        Assert.Equal(ticks, banner.Ticks);
    }

    private sealed class FixtureSession : IAgentSession, ITurnSession, ITaskFeed, ITaskMessages
    {
        public string? PinnedConversation => null;
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("saved", "Synthetic saved chat", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            if (id != "saved") yield break;
            yield return new(false, Enumerable.Range(1, 60).Select(i => Turn($"row-{i}")).ToArray());
            yield return new(true, [Turn("oldest")]);
        }

        private static Agent.PersistedTurn Turn(string id) => new() { Id = id, Role = "user", Content = "Synthetic saved message" };
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            new Agent.StreamProcessResponse[] { new() { FinalResponse = new() } }.ToAsyncEnumerable();
        public IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, CancellationToken token) => new Agent.TaskSubscriptionEvent[]
            {
                new() { Task = new() { TaskId = "task", ChildId = "child", Task = "Synthetic task", Status = "running" } },
                new() { SnapshotComplete = true }
            }.ToAsyncEnumerable();
        public Task<Agent.GetTaskMessagesResponse> ReadTaskMessagesAsync(string parent, string task, string child,
            CancellationToken token) => Task.FromResult(new Agent.GetTaskMessagesResponse()
            {
                Messages = { new Agent.TaskMessage { Role = "assistant", Text = "Synthetic task reply" } }
            });
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
