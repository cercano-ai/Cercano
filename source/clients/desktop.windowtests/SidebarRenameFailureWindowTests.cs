using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class SidebarRenameFailureWindowTests(ITestOutputHelper output)
{
    private const string OldTitle = "Restored connectivity…";
    private const string NewTitle = "Connectivity follow-up";
    private const string SelectedTitle = "Synthetic selected chat";

    [AvaloniaFact]
    public async Task RejectedRenameOfUnselectedChatStaysOpenAndCanBeRetried()
    {
        using var lifetime = new CancellationTokenSource();
        using var session = new Session();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "synthetic", lifetime.Token);
        model.Selected = model.Chats.Single(c => c.Id == "a");
        await model.HistoryLoaded;

        var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
        try
        {
            window.Show();
            Settle(window);
            AssertSidebar(window, model, OldTitle, NewTitle);

            var chatButton = window.GetVisualDescendants().OfType<Button>().Single(b =>
                b.IsEffectivelyVisible && b.Content is TextBlock && b.DataContext is SidebarEntry { Chat.Id: "b" });
            var point = chatButton.TranslatePoint(new Point(chatButton.Bounds.Width / 2, chatButton.Bounds.Height / 2), window);
            Assert.NotNull(point);
            window.MouseMove(point.Value);
            Settle(window);

            var actions = window.GetVisualDescendants().OfType<Button>().Single(b =>
                b.IsEffectivelyVisible && b.Classes.Contains("chat-actions") &&
                b.DataContext is SidebarEntry { Chat.Id: "b" });
            var menu = Assert.IsType<MenuFlyout>(actions.Flyout);
            Click(actions);
            Settle(window);
            Assert.True(menu.IsOpen);
            Click(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Rename…")));
            Settle(window);

            var dialog = Assert.Single(window.OwnedWindows);
            Assert.Equal("Rename chat", dialog.Title);
            var title = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>());
            var save = FindSave(dialog);
            Assert.Equal(OldTitle, title.Text);
            Assert.True(title.IsFocused);
            title.SelectAll();
            dialog.KeyTextInput(NewTitle);
            Settle(dialog);
            Assert.Equal(NewTitle, title.Text);
            Assert.True(save.IsEffectivelyEnabled);

            Click(save);
            await WaitUntilAsync(window, () => session.Requests.Count > 0, "First rename request did not arrive.");
            var stayedOpenWhileSaving = dialog.IsVisible && window.OwnedWindows.Contains(dialog);
            var saveEnabledWhileSaving = save.IsEffectivelyEnabled;
            if (stayedOpenWhileSaving)
            {
                Click(save);
                Settle(dialog);
            }
            Assert.Equal([("b", NewTitle)], session.Requests);
            AssertSidebar(window, model, OldTitle, NewTitle);

            // Complete the rejection even if the pending UI is broken, so the red run
            // distinguishes a silent close from a request that never reached the session.
            session.FirstReply.SetResult(false);
            await WaitUntilAsync(window, () => !model.RenamePending("b"), "Rejected rename did not finish.");
            var stayedOpenAfterRejection = dialog.IsVisible && window.OwnedWindows.Contains(dialog);
            output.WriteLine($"Dialog visible during save: {stayedOpenWhileSaving}; after rejection: {stayedOpenAfterRejection}; workspace status: {model.Status}");
            AssertSidebar(window, model, OldTitle, NewTitle);
            Assert.True(stayedOpenWhileSaving, "The rename dialog closed before the rename request completed.");
            Assert.False(saveEnabledWhileSaving, "Save should be disabled while the rename is pending.");
            Assert.True(stayedOpenAfterRejection, "The rename dialog should stay open after the request is rejected.");
            Settle(dialog);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t =>
                t.IsEffectivelyVisible && t.Bounds.Width > 0 && t.Bounds.Height > 0 && t.Text is { } text &&
                (text.Contains("could not", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("try again", StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(NewTitle, title.Text);
            save = FindSave(dialog);
            Assert.True(save.IsEffectivelyEnabled, "The entered title should be ready to retry without retyping.");

            var closed = false;
            dialog.Closed += (_, _) => closed = true;
            Click(save);
            await WaitUntilAsync(window, () => session.Requests.Count > 1, "Retry did not reach the session.");
            Assert.True(dialog.IsVisible, "The dialog should stay open until the retry is confirmed.");
            session.RetryReply.SetResult(true);
            await WaitUntilAsync(window, () => closed, "The dialog did not close after the retry succeeded.");
            Assert.DoesNotContain(dialog, window.OwnedWindows);
            Assert.Equal([("b", NewTitle), ("b", NewTitle)], session.Requests);
            AssertSidebar(window, model, NewTitle, OldTitle);
        }
        finally
        {
            lifetime.Cancel();
            foreach (var owned in window.OwnedWindows.ToArray()) owned.Close();
            window.Close();
        }
    }

    private static Button FindSave(Window dialog) => dialog.GetVisualDescendants().OfType<Button>()
        .Single(b => Equals(b.Content, "Rename") || Equals(b.Content, "Save"));

    private static void AssertSidebar(Window window, WorkspaceViewModel model, string expected, string absent)
    {
        Settle(window);
        var titles = window.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && t.Classes.Contains("chat-title")).Select(t => t.Text).ToArray();
        Assert.Contains(expected, titles);
        Assert.DoesNotContain(absent, titles);
        Assert.Contains(SelectedTitle, titles);
        Assert.Equal("a", model.Selected?.Id);
        Assert.Equal(expected, model.Chats.Single(c => c.Id == "b").Title);
    }

    private static void Click(Control control)
    {
        var root = Assert.IsAssignableFrom<TopLevel>(TopLevel.GetTopLevel(control));
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), root);
        Assert.NotNull(point);
        root.MouseMove(point.Value);
        root.MouseDown(point.Value, MouseButton.Left);
        root.MouseUp(point.Value, MouseButton.Left);
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static async Task WaitUntilAsync(Window window, Func<bool> condition, string message)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        do
        {
            Settle(window);
            if (condition()) return;
            await Task.Delay(10);
        } while (!timeout.IsCancellationRequested);
        Assert.Fail(message);
    }

    private sealed class Session : IAgentSession, IChatRenameSession
    {
        private string otherTitle = OldTitle;
        public List<(string Id, string Title)> Requests { get; } = [];
        public TaskCompletionSource<bool> FirstReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> RetryReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> RenameAsync(string id, string title, CancellationToken token)
        {
            Requests.Add((id, title));
            var reply = Requests.Count == 1 ? FirstReply : RetryReply;
            if (!await reply.Task.WaitAsync(token)) return false;
            if (id != "b") return false;
            otherTitle = title;
            return true;
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([
                new("a", SelectedTitle, "/synthetic/project", ""),
                new("b", otherTitle, "/synthetic/project", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
