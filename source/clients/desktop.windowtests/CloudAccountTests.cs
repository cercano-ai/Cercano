using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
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
            window.UpdateLayout();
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
                var field = controls.OfType<TextBox>().Single(x => x.PlaceholderText == "Paste Claude code or callback URL");
                Assert.Equal('•', field.PasswordChar);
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

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelingKeyEntryClearsWithoutSubmitting(bool cancelPage)
    {
        using var session = new Fake("", true);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, session.Address, default);
        var page = new CloudAccounts(vm);
        using var stop = new CancellationTokenSource();
        var window = new Window { Content = page };
        window.Show();
        try
        {
            await page.RefreshAsync(stop.Token);
            var field = OpenKeyEntry(page);
            Assert.NotEqual('\0', field.PasswordChar);
            Assert.False(field.RevealPassword);
            Assert.False(field.IsUndoEnabled);
            field.Text = "fixture-key-to-discard";

            if (cancelPage) stop.Cancel();
            else Click(FindButton(page, "Cancel key entry"));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            Assert.True(string.IsNullOrEmpty(field.Text));
            Assert.Empty(session.KeySubmissions);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavingKeyClearsAndSubmitsOnlyOnce(bool fails)
    {
        const string key = "fixture-key-to-submit";
        const string rawError = "fixture backend diagnostic: " + key;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new Fake("", true) { KeySave = completion.Task };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, session.Address, default);
        var page = new CloudAccounts(vm);
        using var stop = new CancellationTokenSource();
        var window = new Window { Content = page };
        window.Show();
        try
        {
            await page.RefreshAsync(stop.Token);
            var field = OpenKeyEntry(page);
            field.Text = key;
            var save = FindButton(page, "Save API key");
            Click(save);
            Click(save);

            Assert.Equal(("work", key), Assert.Single(session.KeySubmissions));
            Assert.True(string.IsNullOrEmpty(field.Text));

            if (fails) completion.SetException(new InvalidOperationException(rawError));
            else completion.SetResult(true);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            Assert.True(string.IsNullOrEmpty(field.Text));
            Assert.Single(session.KeySubmissions);
            var controls = page.GetVisualDescendants().ToArray();
            var text = controls.OfType<TextBlock>().Select(x => x.Text)
                .Concat(controls.OfType<SelectableTextBlock>().Select(x => x.Text))
                .Concat(controls.OfType<TextBox>().Select(x => x.Text))
                .Concat(controls.OfType<ContentControl>().Select(x => x.Content as string));
            Assert.DoesNotContain(text, x => x?.Contains("fixture backend diagnostic") == true);
            Assert.DoesNotContain(text, x => x?.Contains(key) == true);
        }
        finally
        {
            completion.TrySetResult(true);
            stop.Cancel();
            window.Close();
        }
    }

    // The terminal activates on explicit selection with no confirmation step
    // (source/clients/cli/internal/ui/wizard_accounts.go confirmCloudAccount and
    // source/clients/cli/internal/slash/config.go /cloud use), so the desktop
    // must activate immediately on the single click and move the marker on reload.
    [AvaloniaFact]
    public async Task ActivatingAnInactiveAccountMovesTheActiveMarkerWithoutAPrompt()
    {
        using var session = new Fake("", false);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, session.Address, default);
        var page = new CloudAccounts(vm);
        var window = new Window { Content = page };
        window.Show();
        try
        {
            await page.RefreshAsync(default);
            window.UpdateLayout();
            Assert.DoesNotContain(page.GetVisualDescendants().OfType<TextBlock>(), x => x.Text?.Contains("  ·  Active") == true);
            Click(FindButton(page, "Set active"));
            window.UpdateLayout();
            Assert.Equal("work", Assert.Single(session.Activated));
            Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == "work  ·  provider  ·  Active");
            Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == "Account activated.");
            Assert.DoesNotContain(page.GetVisualDescendants().OfType<Button>(), x => Equals(x.Content, "Set active"));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ActiveAccountsOfferNoActivationControl()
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
            window.UpdateLayout();
            Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == "work  ·  provider  ·  Active");
            Assert.DoesNotContain(page.GetVisualDescendants().OfType<Button>(), x => Equals(x.Content, "Set active"));
            Assert.Empty(session.Activated);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task FailedActivationShowsAFixedStatusAndReloadsTheInventory()
    {
        const string rawError = "fixture agent diagnostic: activation rejected";
        using var session = new Fake("", false) { ActivationSucceeds = false };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, session.Address, default);
        var page = new CloudAccounts(vm);
        var window = new Window { Content = page };
        window.Show();
        try
        {
            await page.RefreshAsync(default);
            Click(FindButton(page, "Set active"));
            window.UpdateLayout();
            Assert.Empty(session.Activated);
            Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == "Activation not confirmed. The profile may have changed.");
            Assert.DoesNotContain(page.GetVisualDescendants().OfType<TextBlock>(), x => x.Text?.Contains("  ·  Active") == true);
            var text = page.GetVisualDescendants().OfType<TextBlock>().Select(x => x.Text)
                .Concat(page.GetVisualDescendants().OfType<ContentControl>().Select(x => x.Content as string));
            Assert.DoesNotContain(text, x => x?.Contains(rawError) == true);
        }
        finally { window.Close(); }
    }

    // New for read-only catalog browsing: the fake answers ModelsAsync with a
    // canned result and records the requested profile. Existing members are
    // untouched and existing assertions are unchanged.
    [AvaloniaFact]
    public async Task CatalogListsTheSavedProfileModels()
    {
        using var session = new Fake("", true) { CatalogResult = new([new CloudModelSummary("fixture-model", "Fixture Model", 200000,
            CloudModelCapability.Supported, CloudModelCapability.Supported, CloudModelCapability.Unknown,
            CloudModelCapability.Unsupported, ["alias-1"], true, "2026-12-31T00:00:00Z", "fixture-model-2", 250000, 1000000)], false) };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, session.Address, default);
        var page = new CloudAccounts(vm);
        var window = new Window { Content = page };
        window.Show();
        try
        {
            await page.RefreshAsync(default);
            Click(FindButton(page, "Available models"));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            Assert.Equal(["work"], session.CatalogRequests);
            var listing = page.GetVisualDescendants().OfType<TextBlock>().Select(x => x.Text).ToArray();
            Assert.Contains(listing, x => x == "Available models (1)");
            Assert.Contains(listing, x => x == "Fixture Model  ·  fixture-model");
            Assert.Contains(listing, x => x?.Contains("200,000 tokens") == true);
            Assert.Contains(listing, x => x?.Contains("Chat ✓") == true && x.Contains("Tools ✓") && x.Contains("Vision ?") && x.Contains("Reasoning —"));
            Assert.Contains(listing, x => x?.Contains("In $0.25 / Out $1 per 1M tokens") == true);
            Assert.Contains(listing, x => x?.Contains("Deprecated until 2026-12-31T00:00:00Z") == true);
            Assert.Contains(listing, x => x?.Contains("→ use fixture-model-2") == true);
            Assert.True(FindButton(page, "Available models").IsEnabled);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task CatalogFailureShowsAFixedStatusAndAllowsRetry()
    {
        const string rawError = "fixture agent diagnostic: catalog down";
        using var session = new Fake("", true) { CatalogResult = new([], true), CatalogError = rawError };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, session.Address, default);
        var page = new CloudAccounts(vm);
        var window = new Window { Content = page };
        window.Show();
        try
        {
            await page.RefreshAsync(default);
            Click(FindButton(page, "Available models"));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            Assert.Equal(["work"], session.CatalogRequests);
            Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == "Could not load available models. Try again.");
            var text = page.GetVisualDescendants().OfType<TextBlock>().Select(x => x.Text)
                .Concat(page.GetVisualDescendants().OfType<ContentControl>().Select(x => x.Content as string));
            Assert.DoesNotContain(text, x => x?.Contains(rawError) == true);
            Assert.DoesNotContain(page.GetVisualDescendants().OfType<TextBlock>(), x => x.Text?.StartsWith("Available models (") == true);

            // A plain re-fetch on the same button, mirroring the terminal's retry affordance.
            session.CatalogError = null;
            session.CatalogResult = new([new CloudModelSummary("retry-model", "Retry Model", 128000,
                CloudModelCapability.Supported, CloudModelCapability.Unknown, CloudModelCapability.Unknown,
                CloudModelCapability.Unknown, [], false, "", "", null, null)], false);
            Click(FindButton(page, "Available models"));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            Assert.Equal(["work", "work"], session.CatalogRequests);
            Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == "Available models (1)");
            Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == "Retry Model  ·  retry-model");
            Assert.DoesNotContain(page.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == "Could not load available models. Try again.");
        }
        finally { window.Close(); }
    }

    private static TextBox OpenKeyEntry(CloudAccounts page)
    {
        Click(FindButton(page, "Set API key…"));
        var field = page.GetVisualDescendants().OfType<TextBox>().Single(x => x.PlaceholderText == "New API key");
        Assert.True(field.IsVisible);
        return field;
    }

    private static Button FindButton(CloudAccounts page, string label) =>
        page.GetVisualDescendants().OfType<Button>().Single(x => Equals(x.Content, label));

    private static void Click(Button button) =>
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    private sealed class Fake(string url, bool active) : IAgentSession, ICloudLoginSession, ICloudInventory, ICloudRemoval, ICloudActivation, ICloudModelCatalogSession
    {
        public List<string> Removed = new();
        public List<string> Activated = new();
        public bool ActivationSucceeds = true;
        public CloudModelCatalogResult CatalogResult = new([], true);
        public string? CatalogError;
        public List<string> CatalogRequests { get; } = new();
        public Task<CloudModelCatalogResult> ModelsAsync(string profile, CancellationToken token)
        {
            CatalogRequests.Add(profile);
            if (CatalogError != null) throw new Grpc.Core.RpcException(new Grpc.Core.Status(Grpc.Core.StatusCode.Unavailable, CatalogError), "catalog");
            return Task.FromResult(CatalogResult);
        }
        public List<(string Name, string Key)> KeySubmissions { get; } = new();
        public Task KeySave { get; init; } = Task.CompletedTask;
        public Task<bool> RemoveAccountAsync(string name, CancellationToken token)
        {
            Removed.Add(name);
            return Task.FromResult(false);
        }
        public Task<bool> ActivateAsync(string name, CancellationToken token)
        {
            if (ActivationSucceeds) Activated.Add(name);
            return Task.FromResult(ActivationSucceeds);
        }
        public const string Manual = "https://claude.ai/oauth/authorize?manual=true";
        // Reflects activations on reload so the Active marker can move. No existing
        // behavior changes: Activated is empty unless an activation test runs.
        public Task<IReadOnlyList<CloudAccount>> AccountsAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<CloudAccount>>([new("work", "provider", active || Activated.Contains("work"), AcceptsKey: true)]);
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
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token)
        {
            KeySubmissions.Add((name, key));
            return KeySave;
        }
        public void Dispose() { }
    }
}
