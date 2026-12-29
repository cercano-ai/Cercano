using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Automation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Grpc.Core;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class SidebarNewChatWindowTests(ITestOutputHelper output)
{
    [AvaloniaTheory]
    [InlineData(false, "focus")]
    [InlineData(true, "focus")]
    [InlineData(true, "busy")]
    [InlineData(true, "refusal")]
    [InlineData(true, "appearance")]
    [InlineData(true, "loading")]
    [InlineData(true, "moved focus")]
    public async Task SidebarClickAndFirstSend(bool pinned, string check)
    {
        const string prompt = "Synthetic first prompt";
        using var lifetime = new CancellationTokenSource();
        using var old = new Session(pinned ? "old" : null);
        using var fresh = new Session("fresh");
        IAgentSession current = old;
        var vm = new WorkspaceViewModel();
        var pending = new TaskCompletionSource<IAgentSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = new TaskCompletionSource<IAgentSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var history = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (check == "loading") old.HistoryGate = history.Task;
        int acquisitions = 0;
        if (pinned)
        {
            Set("AdoptChat", new Action<IAgentSession>(session => current = session));
            Set("AcquireChat", new Func<CancellationToken, Task<IAgentSession>>(token => ++acquisitions == 1
                ? pending.Task.WaitAsync(token) : retry.Task.WaitAsync(token)));
        }
        await vm.LoadAsync(old, "fixture", lifetime.Token);
        if (!pinned) vm.Selected = Assert.Single(vm.Chats);
        if (check != "loading") await vm.HistoryLoaded.WaitAsync(TimeSpan.FromSeconds(5));
        var window = new MainWindow { Width = 1200, Height = 800, DataContext = vm };
        window.Show();
        try
        {
            Settle();
            var create = window.FindControl<Button>("SidebarNewChat") ?? Assert.Single(Buttons(), b => b.Content is "＋  New chat");
            if (check == "appearance")
            {
                Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(create.Background).Color);
                Assert.Equal("New chat", AutomationProperties.GetName(create));
                var plus = Assert.IsType<Avalonia.Controls.Shapes.Path>(window.FindControl<Control>("NewChatPlus"));
                Assert.NotNull(plus.Data);
                Assert.Equal(1.3, plus.StrokeThickness);
                Assert.True(window.TryFindResource("Orange", window.ActualThemeVariant, out var orange));
                Assert.Equal(Assert.IsAssignableFrom<ISolidColorBrush>(orange).Color,
                    Assert.IsAssignableFrom<ISolidColorBrush>(plus.Stroke).Color);
                var label = Assert.Single(create.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "New chat");
                var plusMid = plus.TranslatePoint(new Point(0, plus.Bounds.Height / 2), window)!.Value.Y;
                var labelMid = label.TranslatePoint(new Point(0, label.Bounds.Height / 2), window)!.Value.Y;
                Assert.InRange(Math.Abs(labelMid - plusMid), 0, 0.5);
                var title = Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(),
                    t => t.Text == "Old chat" && t.Classes.Contains("chat-title"));
                Assert.Equal(title.TranslatePoint(default, window)!.Value.X,
                    plus.TranslatePoint(default, window)!.Value.X, precision: 1);
                Assert.InRange(create.Bounds.Height, 20, 30);
                return;
            }
            var send = Assert.Single(Buttons(), b => b.Content is string text && text.StartsWith("Send  ", StringComparison.Ordinal));
            TextBox Field() => Assert.IsAssignableFrom<TextBox>(window.FindControl<ChatEditor>("Composer")?.Child);
            int clicks = 0;
            create.Click += (_, _) => clicks++;
            if (check == "loading")
            {
                Assert.False(create.IsEffectivelyEnabled);
                Feedback("Wait for the chat to finish loading.");
                Press(create);
                Assert.Equal(0, clicks);
                Assert.Equal(0, acquisitions);
                history.SetResult();
                await vm.HistoryLoaded.WaitAsync(TimeSpan.FromSeconds(5));
                Settle();
                Assert.True(create.IsEffectivelyEnabled);
                return;
            }
            var previousField = Field();
            Probe("before click");
            Click(create);
            Probe("after click");
            Assert.Equal(1, clicks);
            if (pinned)
            {
                Assert.Equal(1, acquisitions);
                Assert.Equal("Opening a new chat…", vm.Status);
                Assert.True(vm.ChangingChat);
                Assert.Equal("old", vm.Selected?.Id);
                Assert.False(vm.CanSend);
                if (check == "busy")
                {
                    Assert.False(create.IsEffectivelyEnabled);
                    Feedback("Opening a new chat…");
                    Press(create);
                    Assert.Equal(1, acquisitions);
                }
                pending.SetException(new RpcException(new Status(StatusCode.Unavailable, "synthetic acquisition failure")));
                await Eventually(() => !vm.ChangingChat);
                Probe("after rejected acquisition");
                Assert.Equal("Could not confirm a new chat. Check the agent before trying again.", vm.Status);
                Assert.Equal("old", vm.Selected?.Id);
                Assert.Same(old, current);
                Assert.NotSame(Field(), window.FocusManager?.GetFocusedElement());
                if (check == "refusal")
                    Feedback("Could not confirm a new chat. Check the agent before trying again.");
                Click(Field());
                window.KeyTextInput("Keep old draft");
                Settle();
                Probe("old composer after failure");
                Assert.True(send.IsEffectivelyEnabled); // An ordinary Send here would still go to old.
                Assert.Equal("Keep old draft", vm.Draft);
                Click(create);
                Assert.True(vm.ChangingChat);
                var help = window.FindControl<Button>("HelpButton")!;
                if (check == "moved focus") Assert.True(help.Focus());
                retry.SetResult(fresh);
                await Eventually(() => !vm.ChangingChat);
                await vm.HistoryLoaded.WaitAsync(TimeSpan.FromSeconds(5));
                Settle();
                Probe("after successful retry");
                Assert.Equal(2, clicks);
                Assert.Equal(2, acquisitions);
                Assert.Same(fresh, current);
                Assert.Equal("fresh", vm.Selected?.Id);
                if (check == "moved focus")
                {
                    Assert.Same(help, window.FocusManager?.GetFocusedElement());
                    return;
                }
            }
            else
            {
                Assert.Null(vm.Selected);
                Assert.Equal(0, acquisitions);
            }
            Assert.Empty(vm.Draft);
            Probe("before typing in current composer");
            Assert.NotSame(previousField, Field());
            Assert.Same(Field(), window.FocusManager?.GetFocusedElement());
            window.KeyTextInput(prompt);
            Settle();
            Probe("before first Send");
            Assert.Equal(prompt, vm.Draft);
            Assert.True(vm.CanSend && send.IsEffectivelyEnabled);
            Click(send);
            await Eventually(() => !vm.CanStop);
            Probe("after first Send");
            var sent = Assert.Single((pinned ? fresh : old).Sends);
            Assert.Equal(prompt, sent.Text);
            Assert.Equal(vm.Selected?.Id, sent.Id);
            if (pinned) Assert.Empty(old.Sends);
            else Assert.True(Guid.TryParse(sent.Id, out _));

            void Feedback(string text)
            {
                var feedback = Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(), b => b.Name == "SidebarNewChatFeedback" && b.IsEffectivelyVisible);
                Assert.Equal(text, feedback.Text);
            }

            IEnumerable<Button> Buttons() => window.GetVisualDescendants().OfType<Button>();
            void Probe(string phase) => output.WriteLine(
                $"{phase}: new.enabled={create.IsEffectivelyEnabled}, clicks={clicks}, acquisitions={acquisitions}, " +
                $"status='{vm.Status}', selected={vm.Selected?.Id ?? "(none)"}, owner={((Session)current).PinnedConversation ?? "(unpinned)"}, " +
                $"changing={vm.ChangingChat}, canSend={vm.CanSend}, send.enabled={send.IsEffectivelyEnabled}, " +
                $"composer.enabled={Field().IsEffectivelyEnabled}, composer.focused={Field().IsFocused}, " +
                $"oldSends={old.Sends.Count}, freshSends={fresh.Sends.Count}");
        }
        finally
        {
            lifetime.Cancel();
            window.Close();
        }

        void Set(string name, object value) => typeof(WorkspaceViewModel)
            .GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, value);
        void Settle()
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        void Click(Control control)
        {
            Assert.True(control.IsEffectivelyVisible && control.IsEffectivelyEnabled);
            Press(control);
        }
        void Press(Control control)
        {
            Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0);
            var location = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
            Assert.NotNull(location);
            window.MouseMove(location.Value);
            window.MouseDown(location.Value, MouseButton.Left);
            window.MouseUp(location.Value, MouseButton.Left);
            Settle();
        }
        async Task Eventually(Func<bool> condition)
        {
            await Task.Run(async () =>
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!await Dispatcher.UIThread.InvokeAsync(condition))
                    await Task.Delay(10, deadline.Token);
            });
            Settle();
        }
    }

    private sealed class Session(string? owner) : IAgentSession, ITurnSession
    {
        public string? PinnedConversation => owner;
        public List<(string Id, string Text)> Sends { get; } = [];
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("old", "Old chat", "", "")]);
        public Task HistoryGate { get; set; } = Task.CompletedTask;
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await HistoryGate.WaitAsync(token);
            yield break;
        }
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token)
        {
            Sends.Add((id, text));
            return AsyncEnumerable.Repeat(new Agent.StreamProcessResponse
            {
                FinalResponse = new Agent.ProcessRequestResponse { Output = "Synthetic reply" }
            }, 1);
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
