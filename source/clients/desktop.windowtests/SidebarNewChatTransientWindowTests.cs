using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Opening an unrelated transient action (the chat model picker) must not put an
// unsolicited "New chat" warning in the sidebar or shift the chat list.
public sealed class SidebarNewChatTransientWindowTests
{
    private const string Generic = "Finish the current action before starting a new chat.";

    [AvaloniaTheory]
    [InlineData("escape")]
    [InlineData("away")]
    [InlineData("direct")]
    public async Task ModelPickerDoesNotWarnInTheSidebar(string how)
    {
        using var lifetime = new CancellationTokenSource();
        using var agent = new Models();
        var acquisitions = 0;
        var vm = new WorkspaceViewModel
        {
            AcquireChat = _ => { acquisitions++; return Task.FromException<IAgentSession>(new IOException("unused")); },
            AdoptChat = _ => { }
        };
        await vm.LoadAsync(agent, "fixture", lifetime.Token);
        await vm.HistoryLoaded;
        var window = new MainWindow { Width = 1200, Height = 800, DataContext = vm };
        window.Show();
        try
        {
            Settle(window);
            var create = window.FindControl<Button>("SidebarNewChat")!;
            var list = window.FindControl<ListBox>("ChatList")!;
            var listTop = list.TranslatePoint(default, window)!.Value.Y;
            var status = vm.Status;
            Assert.True(create.IsEffectivelyEnabled);
            Assert.Null(VisibleFeedback(window));

            Click(window, window.FindControl<Button>("ChatModelButton")!);
            await Until(() => window.FindControl<Popup>("ModelPopover")!.IsOpen && agent.Reads == 1);
            Settle(window);

            // The guard still holds, but nothing unsolicited appears or moves.
            Assert.False(vm.CanStartSidebarChat);
            Assert.False(create.IsEffectivelyEnabled);
            Assert.Null(vm.SidebarNewChatFeedback);
            Assert.Null(VisibleFeedback(window));
            Assert.Equal(listTop, list.TranslatePoint(default, window)!.Value.Y, precision: 1);
            Assert.Equal(status, vm.Status);
            // Assistive technology still learns why the button is unavailable.
            var help = AutomationProperties.GetHelpText(create);
            Assert.False(string.IsNullOrWhiteSpace(help));
            Assert.NotEqual(Generic, help);
            Assert.Contains("model", help, StringComparison.OrdinalIgnoreCase);

            if (how == "direct")
            {
                // A direct attempt (e.g. /new) is refused with the specific reason only.
                Assert.False(await vm.StartChat());
                Settle(window);
                Assert.Equal(0, acquisitions);
                Assert.NotEqual(Generic, vm.Status);
                Assert.Contains("model", vm.Status, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Finish the current action", vm.Status);
                Assert.Null(VisibleFeedback(window));
                Assert.Equal(listTop, list.TranslatePoint(default, window)!.Value.Y, precision: 1);
                Press(window, Key.Escape, PhysicalKey.Escape);
            }
            else if (how == "escape") Press(window, Key.Escape, PhysicalKey.Escape);
            else Click(window, new Point(700, 500));

            await Until(() => !window.FindControl<Popup>("ModelPopover")!.IsOpen && vm.CanPickSessionModel);
            Settle(window);
            Assert.True(vm.CanStartSidebarChat);
            Assert.True(create.IsEffectivelyEnabled);
            Assert.Null(vm.SidebarNewChatFeedback);
            Assert.Null(VisibleFeedback(window));
            Assert.True(string.IsNullOrEmpty(AutomationProperties.GetHelpText(create)));
            Assert.Equal(status, vm.Status); // A refused attempt's reason does not outlive the picker.
            Assert.Equal(listTop, list.TranslatePoint(default, window)!.Value.Y, precision: 1);
            Assert.Empty(agent.Writes);
            Assert.Equal(0, acquisitions);
        }
        finally
        {
            lifetime.Cancel();
            window.Close();
        }
    }

    private static TextBlock? VisibleFeedback(MainWindow window) => window.GetVisualDescendants().OfType<TextBlock>()
        .SingleOrDefault(b => b.Name == "SidebarNewChatFeedback" && b.IsEffectivelyVisible);

    private static void Settle(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void Press(MainWindow window, Key key, PhysicalKey physical)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, null);
        window.KeyRelease(key, RawInputModifiers.None, physical, null);
        Settle(window);
    }

    private static void Click(MainWindow window, Control control)
    {
        window.UpdateLayout();
        Click(window, new Rect(control.TranslatePoint(default, window)!.Value, control.Bounds.Size).Center);
    }

    private static void Click(MainWindow window, Point point)
    {
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Settle(window);
    }

    private static async Task Until(Func<bool> done, [CallerArgumentExpression(nameof(done))] string? what = null)
    {
        for (var i = 0; i < 150 && !done(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(done(), what);
    }

    private sealed class Models : IAgentSession, ITurnSession, ISessionModelSession
    {
        public string? PinnedConversation => "mine";
        public int Reads { get; private set; }
        public List<string?> Writes { get; } = [];

        public Task<SessionModelOffer> ReadSessionModelAsync(string id, string workDir, CancellationToken token)
        {
            Reads++;
            var status = new SessionModelStatus(new("work", "gpt-mid"), null,
                [new("premium", "gpt-big"), new("standard", "gpt-mid"), new("economy", "gpt-small")]);
            return Task.FromResult(new SessionModelOffer(status, true, (choice, _) =>
            {
                Writes.Add(choice.Tier);
                return Task.FromResult(status);
            }));
        }

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            yield break;
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("mine", "Mine", "", ""), new("other", "Other", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
