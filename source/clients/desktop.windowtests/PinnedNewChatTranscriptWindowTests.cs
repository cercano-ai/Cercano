using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class PinnedNewChatTranscriptWindowTests(ITestOutputHelper output)
{
    private const string OldId = "synthetic-old";
    private const string FreshId = "synthetic-fresh";
    private const string OldPrompt = "Synthetic old prompt";
    private const string OldReply = "Synthetic old reply";

    [AvaloniaFact]
    public async Task PinnedNewChatClearsVisibleHistoryAndRetainsSelectedRowBeforeFirstSend()
    {
        var oldChat = new ChatSummary(OldId, "Old conversation", "", "");
        var refreshedOldChat = oldChat with { Title = "Refreshed old conversation" };
        using var lifetime = new CancellationTokenSource();
        using var old = new Session(OldId, oldChat);
        // The agent inventory has no row for the fresh conversation before its first send.
        using var fresh = new Session(FreshId, refreshedOldChat);
        var acquire = new TaskCompletionSource<IAgentSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var switched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int acquisitions = 0;
        IAgentSession? adopted = null;
        var vm = new WorkspaceViewModel
        {
            AcquireChat = token => { acquisitions++; return acquire.Task.WaitAsync(token); },
            AdoptChat = session => adopted = session
        };
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.ChangingChat) && !vm.ChangingChat && acquisitions != 0)
                switched.TrySetResult();
        };
        await vm.LoadAsync(old, "fixture", lifetime.Token);
        await vm.HistoryLoaded.WaitAsync(TimeSpan.FromSeconds(5));

        var window = new MainWindow { Width = 1200, Height = 800, DataContext = vm };
        window.Show();
        try
        {
            var history = Assert.IsType<MainChatHistoryView>(window.FindControl<MainChatHistoryView>("MainHistory"));
            var list = Assert.IsType<ListBox>(window.FindControl<ListBox>("ChatList"));
            var create = Assert.IsType<Button>(window.FindControl<Button>("SidebarNewChat"));
            Settle();
            Probe("before click");
            Assert.Equal(OldId, vm.Selected?.Id);
            Assert.Equal(2, vm.Transcript.Count);
            Assert.Contains(OldPrompt, VisibleText());
            Assert.Contains(OldReply, VisibleText());
            Assert.True(create.IsEffectivelyVisible && create.IsEffectivelyEnabled);
            Assert.Equal("New chat", AutomationProperties.GetName(create));

            var center = create.TranslatePoint(new Point(create.Bounds.Width / 2, create.Bounds.Height / 2), window);
            Assert.True(center.HasValue);
            window.MouseMove(center.Value);
            window.MouseDown(center.Value, MouseButton.Left);
            window.MouseUp(center.Value, MouseButton.Left);
            Probe("after click, before acquisition completes");
            Assert.Equal(1, acquisitions);
            acquire.SetResult(fresh);
            await switched.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await vm.HistoryLoaded.WaitAsync(TimeSpan.FromSeconds(5));
            Settle();
            Probe("after opening fresh chat");
            Assert.Same(fresh, adopted);
            AssertFreshChat();

            await vm.RefreshMetadataAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Settle();
            Probe("after metadata refresh");
            Assert.True(fresh.ListCalls > 0);
            Assert.Contains(vm.Chats, c => c.Id == OldId && c.Title == refreshedOldChat.Title);
            AssertFreshChat();

            void AssertFreshChat()
            {
                Assert.Equal(FreshId, vm.Selected?.Id);
                Assert.True(history.IsEffectivelyVisible && history.Bounds.Height > 0);
                Assert.DoesNotContain(OldPrompt, VisibleText());
                Assert.DoesNotContain(OldReply, VisibleText());
                Assert.Equal(0, vm.Transcript.Count);
                Assert.DoesNotContain(history.GetVisualDescendants().OfType<TranscriptTemplate>(), r => r.IsEffectivelyVisible);
                Assert.Equal(0, old.SendCalls);
                Assert.Equal(0, fresh.SendCalls);

                var row = Assert.Single(SidebarRows(), r => r.DataContext is SidebarEntry { Chat.Id: FreshId });
                Assert.Contains("selected", row.Classes);
                Assert.Contains(row.GetVisualDescendants().OfType<TextBlock>(), t =>
                    t.Classes.Contains("chat-title") && t.Text == "New chat" && t.IsEffectivelyVisible && t.Bounds.Height > 0);
                var viewport = Assert.Single(list.GetVisualDescendants().OfType<ScrollViewer>());
                var top = row.TranslatePoint(default, viewport);
                Assert.True(top.HasValue && row.Bounds.Height > 0 && top.Value.Y >= -0.5 &&
                    top.Value.Y + row.Bounds.Height <= viewport.Viewport.Height + 0.5,
                    $"Fresh row at {top}, height {row.Bounds.Height}, viewport {viewport.Viewport}");
            }

            IEnumerable<Border> SidebarRows() => list.GetVisualDescendants().OfType<Border>()
                .Where(r => r.IsEffectivelyVisible && r.Classes.Contains("chat-row"));

            string?[] VisibleText() => history.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Where(t => t.IsEffectivelyVisible && t.Bounds.Width > 0 && t.Bounds.Height > 0)
                .Select(t => t.Inlines is { Count: > 0 } inlines ? string.Concat(inlines.OfType<Run>().Select(r => r.Text)) : t.Text)
                .ToArray();

            void Probe(string phase) => output.WriteLine(
                $"{phase}: selected={vm.Selected?.Id}, acquiring={vm.ChangingChat}, acquisitions={acquisitions}, " +
                $"adopted={(adopted as Session)?.PinnedConversation}, status='{vm.Status}', " +
                $"rows={vm.Transcript.Count}, text=[{string.Join(" | ", VisibleText())}], " +
                $"sidebar=[{string.Join(" | ", SidebarRows().Select(r => $"{(r.DataContext as SidebarEntry)?.Label}:{r.Classes.Contains("selected")}"))}], " +
                $"fresh lists={fresh.ListCalls}, sends={old.SendCalls}/{fresh.SendCalls}");
        }
        finally
        {
            lifetime.Cancel();
            window.Close();
        }

        void Settle()
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }

    private sealed class Session(string pin, ChatSummary listedChat) : IAgentSession, ITurnSession
    {
        public string PinnedConversation => pin;
        public int ListCalls { get; private set; }
        public int SendCalls { get; private set; }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ListCalls++;
            return Task.FromResult<IReadOnlyList<ChatSummary>>([listedChat]);
        }

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (id == OldId)
                yield return new HistoryPage(false,
                [
                    new() { Id = "old-prompt", Role = "user", Content = OldPrompt },
                    new() { Id = "old-reply", Role = "assistant", Content = OldReply }
                ]);
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token)
        {
            SendCalls++;
            throw new NotSupportedException("This test must stop before the first send.");
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
