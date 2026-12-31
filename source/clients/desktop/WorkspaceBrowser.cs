namespace Cercano.Desktop;

// Browser preview tabs. Offline only: nothing creates BrowserTabs by default and
// Markdown links keep their existing routing. A host (or a test) must inject
// Browsers and call OpenSimulatedBrowserPreview explicitly.
public sealed partial class WorkspaceViewModel
{
    internal const int BrowserPreviewBlock = -4;
    internal const string BrowserSessionText = "Temporary session";

    private BrowserTabs? browsers;

    /// Optional browser runtime. Null leaves every browser action unavailable.
    internal BrowserTabs? Browsers
    {
        get => browsers;
        set
        {
            if (ReferenceEquals(browsers, value)) return;
            if (browsers != null) browsers.Changed -= BrowserChanged;
            browsers = value;
            if (browsers != null) browsers.Changed += BrowserChanged;
            SyncBrowserSelection();
        }
    }

    private PreviewTab? ActiveBrowserTab() =>
        activePreview is { IsBrowser: true } tab && Selected is { } chat &&
        previewItems.TryGetValue(chat.Id, out var items) && items.Contains(tab) ? tab : null;

    public bool ShowingBrowserPreview => ActiveBrowserTab() != null;

    /// Origin of the page the engine actually committed; empty until then. Never the requested URL.
    public string BrowserOrigin =>
        ActiveBrowserTab() is { } tab && Selected is { } chat && browsers?.Committed(chat.Id, tab) is { } url
            ? Origin(url) : "";

    public bool HasBrowserOrigin => BrowserOrigin.Length != 0;

    /// Content control of the selected chat's active, healthy browser tab. Null on failure,
    /// close, chat switch, another tab and shutdown. The window hosts it below the header.
    internal Avalonia.Controls.Control? BrowserView =>
        ActiveBrowserTab() is { } tab && Selected is { } chat ? browsers?.View(chat.Id, tab) : null;

    public string BrowserStatus => ActiveBrowserState() switch
    {
        BrowserState.Loading => "Loading…",
        BrowserState.Ready => "Loaded",
        BrowserState.Failed => "The page could not be shown.",
        BrowserState.Crashed => "The browser stopped unexpectedly.",
        _ => ShowingBrowserPreview ? "Browser unavailable" : ""
    };

    public string BrowserControlStatus => ActiveBrowserTab() is { } tab && Selected is { } chat
        ? browsers?.AgentControls(chat.Id, tab) == true ? "Agent is controlling this tab" : "You control this tab"
        : "";

    public bool CanRetryBrowser => ActiveBrowserState() is BrowserState.Failed or BrowserState.Crashed;
    public bool CanTakeBrowserControl => ActiveBrowserTab() is { } tab && Selected is { } chat &&
        browsers?.AgentControls(chat.Id, tab) == true;
    public bool CanCloseBrowser => ShowingBrowserPreview;

    private BrowserState? ActiveBrowserState() =>
        ActiveBrowserTab() is { } tab && Selected is { } chat ? browsers?.State(chat.Id, tab) : null;

    internal static string Origin(Uri url) =>
        $"{url.Scheme}://{url.IdnHost}{(url.IsDefaultPort ? "" : ":" + url.Port)}";

    /// Explicit internal entry point for a simulated HTTPS preview. Not wired to links.
    internal PreviewTab? OpenSimulatedBrowserPreview(string target)
    {
        if (browsers == null || Selected is not { } chat || ChangingChat || lifetime.IsCancellationRequested ||
            TryGetHttpsLink(target) is not { } url) return null;
        CancelMarkdownLinkRequest();
        var items = previewItems.TryGetValue(chat.Id, out var list) ? list : previewItems[chat.Id] = [];
        var tab = new PreviewTab(url.IdnHost, "", BrowserPreviewBlock, active: false, url.AbsoluteUri);
        items.Add(tab);
        activePreview = tab;
        PublishActiveBlock();
        browsers.Open(chat.Id, tab, url);
        RefreshBrowserHeader();
        RevealPreview?.Invoke();
        return tab;
    }

    /// Simulated in-tab navigation for the visible browser tab. Previous callbacks become stale.
    internal bool NavigateSimulatedBrowser(string target)
    {
        if (ActiveBrowserTab() is not { } tab || Selected is not { } chat || browsers == null ||
            TryGetHttpsLink(target) is not { } url || browsers.State(chat.Id, tab) is BrowserState.Failed or BrowserState.Crashed)
            return false;
        browsers.Navigate(chat.Id, tab, url);
        return true;
    }

    /// Trusted binding for the active, visible, ready browser tab of the selected chat: its owner,
    /// live temporary session, current navigation and committed HTTPS origin. Null otherwise.
    /// A broker passes this to BrowserControlPolicy.Bind; page content never supplies it.
    internal BrowserTarget? BrowserControlTarget(string taskId) =>
        BrowserControlAvailable() is { } at && browsers != null ? browsers.Target(at.Chat, at.Tab, taskId) : null;

    private (string Chat, PreviewTab Tab)? BrowserControlAvailable() =>
        !ChangingChat && !lifetime.IsCancellationRequested && ActiveBrowserTab() is { } tab &&
        Selected is { } chat && !string.IsNullOrWhiteSpace(chat.Id) ? (chat.Id, tab) : null;

    /// Records agent control of the visible browser tab. The lease must be bound to this tab's
    /// current target (owner chat, session, navigation and committed origin).
    internal bool GrantBrowserControl(BrowserControlLease lease)
    {
        if (BrowserControlAvailable() is not { } at || browsers == null ||
            !ReferenceEquals(lease.Target.Tab, at.Tab) || lease.Target.Owner.Conversation != at.Chat)
            return false;
        return browsers.Grant(at.Chat, at.Tab, lease);
    }

    public void RetryBrowser()
    {
        if (!CanRetryBrowser || ActiveBrowserTab() is not { } tab || Selected is not { } chat) return;
        browsers!.Retry(chat.Id, tab);
    }

    public void TakeBrowserControl()
    {
        if (ActiveBrowserTab() is { } tab && Selected is { } chat) browsers?.TakeControl(chat.Id, tab);
    }

    public void CloseBrowser()
    {
        if (ActiveBrowserTab() is { } tab) ClosePreviewTab(tab);
    }

    /// Releases every browser surface and agent lease. Called once on window close.
    internal void ShutdownBrowsers()
    {
        var owned = browsers;
        Browsers = null;
        owned?.Dispose();
        RefreshBrowserHeader();
    }

    private void CloseBrowserTab(string chat, PreviewTab tab)
    {
        if (tab.IsBrowser) browsers?.Close(chat, tab);
    }

    // Called whenever the active preview may have changed (tab, chat or close).
    private void SyncBrowserSelection()
    {
        browsers?.Select(Selected?.Id ?? "", ActiveBrowserTab());
        RefreshBrowserHeader();
    }

    private void BrowserChanged() => RefreshBrowserHeader();

    private void RefreshBrowserHeader()
    {
        Changed(nameof(ShowingBrowserPreview));
        Changed(nameof(ShowingImagePreview));
        Changed(nameof(BrowserOrigin));
        Changed(nameof(HasBrowserOrigin));
        Changed(nameof(BrowserStatus));
        Changed(nameof(BrowserControlStatus));
        Changed(nameof(CanRetryBrowser));
        Changed(nameof(CanTakeBrowserControl));
        Changed(nameof(CanCloseBrowser));
        Changed(nameof(BrowserView));
    }
}
