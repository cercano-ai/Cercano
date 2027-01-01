using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// New chat (pointer) → type exact "/d" → Enter, with default appearance settings,
// for a pinned fresh owner and an unpinned session, compared with the Send button.
// The session is synthetic: a dispatched turn is only recorded, never sent to a model.
[Collection("Credential environment")]
public sealed class DevCommandNewChatWindowTests(ITestOutputHelper output)
{
    [AvaloniaTheory]
    [InlineData(true, "enter")]
    [InlineData(true, "send")]
    [InlineData(false, "enter")]
    [InlineData(false, "send")]
    public async Task ExactDevCommandInNewChatDoesSomethingVisible(bool pinned, string submit)
    {
        var originalRepo = Environment.GetEnvironmentVariable("CERCANO_REPO");
        Environment.SetEnvironmentVariable("CERCANO_REPO", null);
        var prefs = Directory.CreateTempSubdirectory("dev-command-prefs-");
        using var lifetime = new CancellationTokenSource();
        using var old = new Session(pinned ? "old" : null);
        using var fresh = new Session("fresh");
        var vm = new WorkspaceViewModel();
        var acquisitions = 0;
        if (pinned)
        {
            Set("AdoptChat", new Action<IAgentSession>(_ => { }));
            Set("AcquireChat", new Func<CancellationToken, Task<IAgentSession>>(_ =>
            {
                acquisitions++;
                return Task.FromResult<IAgentSession>(fresh);
            }));
        }
        await vm.LoadAsync(old, "fixture", lifetime.Token);
        if (!pinned) vm.Selected = Assert.Single(vm.Chats);
        await vm.HistoryLoaded.WaitAsync(TimeSpan.FromSeconds(5));
        var window = new MainWindow { Width = 1200, Height = 800, DataContext = vm };
        window.LoadAppearance(Path.Combine(prefs.FullName, "missing.json")); // actual defaults
        window.Show();
        try
        {
            Settle();
            var editor = window.FindControl<ChatEditor>("Composer")!;
            Assert.Equal(new KeyGesture(Key.Enter), editor.SendGesture);
            var create = window.FindControl<Button>("SidebarNewChat")!;
            var send = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                b => b.Content is string text && text.StartsWith("Send  ", StringComparison.Ordinal));
            TextBox Field() => Assert.IsAssignableFrom<TextBox>(editor.Child);

            Press(create);
            await Eventually(() => !vm.ChangingChat);
            await vm.HistoryLoaded.WaitAsync(TimeSpan.FromSeconds(5));
            Settle();
            Probe("after New chat");
            Assert.Equal(pinned ? "fresh" : null, vm.Selected?.Id);
            Assert.Equal(pinned ? 1 : 0, acquisitions);

            Press(Field());
            window.KeyTextInput("/d");
            Settle();
            Probe("typed");
            Assert.Equal("/d", vm.Draft);
            Assert.Equal("/d", Field().Text);
            Assert.True(vm.CanSend, "Send must be available for /d");
            Assert.True(send.IsEffectivelyEnabled);

            var statusBefore = vm.Status;
            if (submit == "enter")
            {
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            }
            else Press(send);
            Settle();
            Probe("submitted");
            var session = pinned ? fresh : old;
            await Eventually(() => session.Sends.Count != 0 || vm.Status != statusBefore && !vm.CanStop && vm.CanSend, 45);
            await Eventually(() => !vm.CanStop, 10);
            Probe("settled");

            Assert.Empty(pinned ? old.Sends : fresh.Sends);
            var sent = Assert.Single(session.Sends);
            Assert.StartsWith("You are now in Cercano development mode", sent.Text);
            Assert.True(Path.IsPathFullyQualified(sent.DevWorkDir));
            Assert.Equal(vm.Selected?.Id, sent.Id);
            if (pinned) Assert.Equal("fresh", sent.Id);
            Assert.Empty(vm.Draft);
            Assert.StartsWith("DEV · ", vm.WorkingFolder);

            void Probe(string phase) => output.WriteLine(
                $"{phase}: pinned={pinned}, submit={submit}, selected={vm.Selected?.Id ?? "(none)"}, draft='{vm.Draft}', " +
                $"field='{Field().Text}', focused={Field().IsFocused}, canSend={vm.CanSend}, canSubmit={vm.CanSubmit}, " +
                $"send.enabled={send.IsEffectivelyEnabled}, stop={vm.CanStop}, status='{vm.Status}', " +
                $"access='{vm.ComposerAccessStatus}', folder='{vm.WorkingFolder}', rows={vm.Transcript.Count}, " +
                $"sends old={old.Sends.Count} fresh={fresh.Sends.Count}");
        }
        finally
        {
            lifetime.Cancel();
            window.Close();
            Environment.SetEnvironmentVariable("CERCANO_REPO", originalRepo);
            prefs.Delete(true);
        }

        void Set(string name, object value) => typeof(WorkspaceViewModel)
            .GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, value);
        void Settle()
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        void Press(Control control)
        {
            Assert.True(control.IsEffectivelyVisible && control.IsEffectivelyEnabled);
            var location = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
            Assert.NotNull(location);
            window.MouseMove(location.Value);
            window.MouseDown(location.Value, MouseButton.Left);
            window.MouseUp(location.Value, MouseButton.Left);
            Settle();
        }
        async Task Eventually(Func<bool> condition, int seconds = 5)
        {
            await Task.Run(async () =>
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
                while (!await Dispatcher.UIThread.InvokeAsync(condition))
                    await Task.Delay(10, deadline.Token);
            });
            Settle();
        }
    }

    private sealed class Session(string? owner) : IAgentSession, IWorkspaceTurnSession
    {
        public string? PinnedConversation => owner;
        public List<(string Id, string Text, string DevWorkDir)> Sends { get; } = [];
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("old", "Old chat", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
            AsyncEnumerable.Empty<HistoryPage>();
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            SendAsync(id, text, [], "", token);
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, CancellationToken token) => SendAsync(id, text, images, "", token);
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, string devWorkDir, CancellationToken token)
        {
            Sends.Add((id, text, devWorkDir));
            return AsyncEnumerable.Repeat(new Agent.StreamProcessResponse
            {
                FinalResponse = new Agent.ProcessRequestResponse { Output = "Synthetic reply" }
            }, 1);
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
