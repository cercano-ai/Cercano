using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class CloudAccountTests
{
    [AvaloniaTheory]
    [InlineData(false, "https://auth.openai.com/codex/device", true)]
    [InlineData(true, "https://claude.ai/oauth/authorize?state=test", true)]
    [InlineData(true, "https://claude.ai.example.com/oauth/authorize", false)]
    [InlineData(false, "file:///tmp/test", false)]
    public async Task LaunchOnceOnSignIn(bool claude, string url, bool allowed)
    {
        using var session = new Fake(url, !claude);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, session.Address, default);
        var launches = new List<Uri>();
        var page = new CloudAccounts(vm, uri => { launches.Add(uri); return Task.FromResult(true); });
        using var stop = new CancellationTokenSource();
        var window = new Window { Content = page };
        window.Show();
        try
        {
            await page.RefreshAsync(stop.Token);
            Assert.Empty(launches);
            var controls = page.GetVisualDescendants();
            if (!claude) Assert.Contains(controls.OfType<TextBlock>(), x => x.Text == "work  ·  provider  ·  Active");
            var name = controls.OfType<TextBox>().Single(x => x.PlaceholderText == "New account name");
            name.Text = "work";
            Click("Sign in with ChatGPT");
            Assert.Empty(launches);
            name.Text = "test";
            void Click(string label) => controls.OfType<Button>().Single(x => Equals(x.Content, label))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Click(claude ? "Sign in with Claude" : "Sign in with ChatGPT");
            Assert.Equal(claude, session.Activate);
            if (!allowed) { Assert.Empty(launches); return; }
            Assert.Equal(url, Assert.Single(launches).AbsoluteUri);
            if (claude)
            {
                Click("Open in browser");
                Assert.Equal(Fake.Manual, launches.Last().AbsoluteUri);
                var field = controls.OfType<TextBox>().Single(x => x.PasswordChar == '•');
                field.Text = "sample#test";
                Click("Submit code");
                Assert.Equal("login:sample#test", session.Submitted);
                Assert.Empty(field.Text!);
            }
            stop.Cancel();
            Assert.True(session.Token.IsCancellationRequested);
            Assert.All(controls.OfType<SelectableTextBlock>(), x => Assert.True(string.IsNullOrEmpty(x.Text)));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task RemovalRequiresCurrentConfirmation()
    {
        using var session = new Fake("", true);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, session.Address, default);
        var page = new CloudAccounts(vm);
        var window = new Window { Content = page };
        window.Show();
        try
        {
            await page.RefreshAsync(default);
            Button Find(string text) => page.GetVisualDescendants().OfType<Button>().Single(x => Equals(x.Content, text));
            void Click(Button b) => b.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Click(Find("Remove account"));
            var stale = Find("Confirm removal");
            Click(Find("Keep account"));
            Click(stale);
            Assert.Empty(session.Removed);
            Click(Find("Remove account"));
            var confirm = Find("Confirm removal");
            Click(confirm);
            Click(confirm);
            Assert.Equal("work", Assert.Single(session.Removed));
            Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), x => x.Text?.StartsWith("Removal not confirmed") == true);
        }
        finally { window.Close(); }
    }

    private sealed class Fake(string url, bool active) : IAgentSession, ICloudLoginSession, ICloudInventory, ICloudRemoval
    {
        public List<string> Removed = new();
        public Task<bool> RemoveAccountAsync(string name, CancellationToken token)
        {
            Removed.Add(name);
            return Task.FromResult(false);
        }
        public const string Manual = "https://claude.ai/oauth/authorize?manual=true";
        public Task<IReadOnlyList<CloudAccount>> AccountsAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<CloudAccount>>([new("work", "provider", active)]);
        public string Address => "fixture:123";
        public bool CanLogin => true;
        public bool? Activate;
        public CancellationToken Token;
        public string? Submitted;
        public async IAsyncEnumerable<LoginStep> LoginAsync(bool claude, string profile, bool setActive,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            Activate = setActive;
            Token = token;
            var step = new LoginStep(url, claude ? Manual : "", "device", "login", false, false);
            yield return step;
            yield return step;
            await Task.Delay(Timeout.Infinite, token);
        }
        public Task<bool> SubmitCodeAsync(string id, string code, CancellationToken token)
        {
            Submitted = id + ":" + code;
            return Task.FromResult(true);
        }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
