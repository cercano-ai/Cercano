using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Grpc.Core;
using static Cercano.Desktop.SettingsUi;

namespace Cercano.Desktop;

public sealed partial class WorkspaceViewModel
{
    internal ICloudLoginSession? LoginSession => Viewing ? null : agent as ICloudLoginSession;
    internal CancellationToken LoginLifetime => lifetime;
}

public sealed partial class CloudAccounts : UserControl, ISettingsPage
{
    private readonly WorkspaceViewModel workspace;
    private readonly Func<Uri, Task<bool>> launch;
    private readonly StackPanel inventory = new() { Spacing = 8 };
    private readonly HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
    private readonly StackPanel review = new() { Spacing = 12 };
    private readonly Border reviewCard = new() { CornerRadius = new(7), Padding = new(18), IsVisible = false };
    private int inventoryVersion;
    private string? selectedAccount;
    private readonly TextBox profile = new() { PlaceholderText = "New account name", MaxLength = 128 };
    private readonly Button chat = new() { Content = "Sign in with ChatGPT" };
    private readonly Button claude = new() { Content = "Sign in with Claude" };
    private readonly Button cancel = new() { Content = "Cancel" };
    private readonly TextBlock destination = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly SelectableTextBlock link = new() { TextWrapping = TextWrapping.Wrap };
    private readonly SelectableTextBlock device = new() { FontSize = 20 };
    private readonly TextBox code = new() { PlaceholderText = "Paste Claude code or callback URL", PasswordChar = '•', IsUndoEnabled = false };
    private readonly Button submit = new() { Content = "Submit code" };
    private readonly Button open = new() { Content = "Open in browser" };
    private CancellationToken page;
    private CancellationTokenRegistration registration;
    private CancellationTokenSource? attempt;
    private bool activateNew;
    private string loginId = "";
    private Uri? manual;

    public CloudAccounts(WorkspaceViewModel workspace, Func<Uri, Task<bool>>? launcher = null, Action? openRouting = null)
    {
        this.workspace = workspace;
        launch = launcher ?? (uri => TopLevel.GetTopLevel(this)!.Launcher.LaunchUriAsync(uri));
        BindLoginActions();
        profile.Width = 220;
        AutomationProperties.SetName(code, "Claude code or callback URL");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        reviewCard.Child = review;
        Fill(reviewCard, "Surface");
        var signIn = Flow(ActionButton(open), ActionButton(submit, ActionKind.Primary), ActionButton(cancel));
        signIn.Bind(IsVisibleProperty, cancel.GetObservable(IsVisibleProperty)); // No gap while idle.
        var page = Page("Cloud accounts", "Choose the models each account uses for Premium, Standard and Light tasks.",
            inventory, reviewCard,
            Group("Add account",
                Row("Account name", "", profile),
                Stack(12, Ink(destination), Flow(ActionButton(chat, ActionKind.Primary), ActionButton(claude, ActionKind.Primary)))),
            Stack(12, Ink(status, "Body"), Ink(device, "Strong"), Ink(link, "Link"), code, signIn));
        if (openRouting != null)
        {
            var routing = ActionButton(new Button { Content = "Configure task routing  →" });
            routing.Click += (_, _) => openRouting();
            page.Children.Add(routing);
        }
        Content = page;
        chat.Click += async (_, _) => await Start(false);
        claude.Click += async (_, _) => await Start(true);
        cancel.Click += (_, _) => Reset("Sign-in stopped. Check accounts before trying again.");
        Reset("");
    }

    private void BindLoginActions()
    {
        submit.Click += async (_, _) => await Submit();
        open.Click += async (_, _) => { if (attempt is {} a && manual != null) await Launch(a, manual); };
    }

    public Task RefreshAsync(CancellationToken token)
    {
        registration.Dispose();
        page = token;
        qualityDrafts.Clear();
        var agent = workspace.LoginSession;
        destination.Text = agent == null ? "Not connected" : $"The agent at {agent.Address} stores the sign-in.";
        Reset(agent?.CanLogin == true ? "" : "Sign-in is unavailable.");
        registration = token.Register(() => Reset(""));
        return LoadInventory(token);
    }

    private async Task LoadInventory(CancellationToken token)
    {
        inventoryVersion++;
        inventory.Children.Clear();
        ClearReview();
        names.Clear();
        activateNew = false;
        if (workspace.LoginSession is not ICloudInventory source) return;
        inventory.Children.Add(Card(Text("Loading accounts…")));
        try
        {
            var accounts = await source.AccountsAsync(token);
            if (token.IsCancellationRequested || workspace.LoginSession != source) return;
            inventory.Children.Clear();
            activateNew = !accounts.Any(account => account.Active);
            foreach (var account in accounts) { names.Add(account.Name); names.Add(account.DisplayName); }
            if (accounts.Count != 0) inventory.Children.Add(ProfileView(accounts, token));
            else inventory.Children.Add(Card(Text("No accounts configured.")));
        }
        catch (Exception e) when (e is RpcException or IOException or OperationCanceledException or InvalidOperationException)
        {
            if (token.IsCancellationRequested || workspace.LoginSession != source) return;
            inventory.Children.Clear();
            inventory.Children.Add(Card(Text("Could not load accounts.")));
        }
    }

    private void Reset(string message)
    {
        var old = attempt;
        attempt = null;
        old?.Cancel();
        ClearReview();
        inventory.IsEnabled = true;
        loginId = "";
        manual = null;
        device.Text = link.Text = code.Text = "";
        cancel.IsVisible = device.IsVisible = link.IsVisible = open.IsVisible = code.IsVisible = submit.IsVisible = false;
        chat.IsEnabled = claude.IsEnabled = profile.IsEnabled = !page.IsCancellationRequested && workspace.LoginSession?.CanLogin == true;
        status.Text = message;
    }

    private static Uri ProviderPage(string url, bool isClaude)
    {
        var expected = isClaude ? "https://claude.ai/oauth/authorize" : "https://auth.openai.com/codex/device";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
            uri.GetLeftPart(UriPartial.Path) != expected || uri.Fragment.Length != 0 || url.Any(char.IsControl))
            throw new InvalidDataException();
        return uri;
    }

    private async Task Launch(CancellationTokenSource current, Uri uri)
    {
        if (attempt != current || current.IsCancellationRequested) return;
        try { if (await launch(uri)) return; }
        catch (Exception) { /* Native launcher errors can contain the grant URL. */ }
        if (attempt == current) status.Text = "Could not open the browser. Copy the link below.";
    }

    private async Task Start(bool isClaude)
    {
        if (attempt != null || page.IsCancellationRequested || workspace.LoginSession is not { CanLogin: true } agent) return;
        var name = profile.Text?.Trim();
        if (string.IsNullOrEmpty(name)) { status.Text = "Enter a new account name."; return; }
        if (names.Contains(name)) { status.Text = "This name is already in use."; return; }
        await RunLogin(agent, isClaude, token => agent.LoginAsync(isClaude, name, activateNew, token), true);
    }

    private async Task RunLogin(ICloudLoginSession agent, bool isClaude,
        Func<CancellationToken, IAsyncEnumerable<LoginStep>> begin, bool creating)
    {
        using var current = CancellationTokenSource.CreateLinkedTokenSource(page, workspace.LoginLifetime);
        ClearReview();
        inventory.IsEnabled = false;
        attempt = current;
        chat.IsEnabled = claude.IsEnabled = profile.IsEnabled = false;
        cancel.IsVisible = true;
        status.Text = "Starting sign-in…";
        bool signedIn = false;
        var result = "Sign-in not confirmed. Check accounts before trying again.";
        try
        {
            await foreach (var step in begin(current.Token))
            {
                if (attempt != current || current.IsCancellationRequested || workspace.LoginSession != agent) return;
                if (step.Done) { if (step.Ok) { signedIn = true; result = "Signed in."; } break; }
                if (manual != null) continue;
                var url = ProviderPage(step.Url, isClaude);
                manual = isClaude && step.ManualUrl.Length > 0 ? ProviderPage(step.ManualUrl, true) : url;
                link.Text = manual.AbsoluteUri;
                link.IsVisible = open.IsVisible = true;
                device.Text = step.UserCode;
                device.IsVisible = !isClaude;
                loginId = isClaude ? step.LoginId : "";
                code.IsVisible = submit.IsEnabled = submit.IsVisible = loginId.Length > 0;
                status.Text = isClaude ? "Finish in the browser. For another machine, use the link below." : "Enter this code in the browser.";
                await Launch(current, url);
            }
        }
        catch (Exception e) when (e is RpcException or IOException or InvalidDataException or OperationCanceledException or InvalidOperationException) { }
        finally { if (attempt == current) Reset(result); }
        if (creating && signedIn && !page.IsCancellationRequested && workspace.LoginSession == agent) await LoadInventory(page);
    }

    private async Task Submit()
    {
        if (attempt is not {} current || current.IsCancellationRequested || loginId.Length == 0 ||
            workspace.LoginSession is not { CanLogin: true } agent || string.IsNullOrWhiteSpace(code.Text)) return;
        submit.IsEnabled = false;
        var value = code.Text.Trim();
        code.Text = "";
        try
        {
            if (!await agent.SubmitCodeAsync(loginId, value, current.Token) && attempt == current)
            {
                status.Text = "Code rejected. Check the code and try again.";
                submit.IsEnabled = true;
            }
        }
        catch (Exception e) when (e is RpcException or IOException or OperationCanceledException or InvalidOperationException)
        {
            if (attempt == current) status.Text = "Code submission not confirmed. Waiting for sign-in.";
        }
    }
}
