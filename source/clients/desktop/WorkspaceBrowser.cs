namespace Cercano.Desktop;

// Browser preview tabs. Nothing creates BrowserTabs by default and Markdown links keep
// their existing routing unless a host injects Browsers AND sets BrowserBeta.
public sealed partial class WorkspaceViewModel
{
    internal const int BrowserPreviewBlock = -4;
    internal const string BrowserSessionText = "Temporary session";

    internal const string BrowserBetaWarningText = "Local Chromium beta — security updates pending. Avoid sensitive sites.";

    private BrowserTabs? browsers;
    private bool browserBeta;

    /// Opt-in local browser beta. Only when true (and Browsers is injected) do deliberately
    /// activated HTTPS transcript links open in the browser pane. Beta never grants agent control.
    internal bool BrowserBeta
    {
        get => browserBeta;
        set
        {
            if (browserBeta == value) return;
            browserBeta = value;
            // Leaving or entering beta ends any agent control of the visible tab.
            if (ActiveBrowserTab() is { } tab && Selected is { } chat) browsers?.TakeControl(chat.Id, tab);
            RefreshBrowserHeader();
        }
    }

    /// Persistent trusted warning in the application header while a beta browser tab is shown.
    public bool ShowBrowserBetaWarning => browserBeta && ShowingBrowserPreview;
    public string BrowserBetaWarning => ShowBrowserBetaWarning ? BrowserBetaWarningText : "";

    private bool CanCommandBrowser => ActiveBrowserTab() is { } tab && Selected is { } chat &&
        browsers?.CanNavigate(chat.Id, tab) == true;
    public bool CanGoBackBrowser => CanCommandBrowser;
    public bool CanGoForwardBrowser => CanCommandBrowser;
    public bool CanReloadBrowser => CanCommandBrowser;
    public bool ShowBrowserNavigation => browserBeta && ShowingBrowserPreview;

    /// Committed HTTPS URL of the visible tab, revalidated; never the requested URL.
    private Uri? CommittedBrowserHttps() =>
        ActiveBrowserTab() is { } tab && Selected is { } chat && browsers?.Committed(chat.Id, tab) is { } url &&
        TryGetHttpsLink(url.AbsoluteUri) is { } safe && BrowserRoute.Origin(safe) != null ? safe : null;

    public bool CanOpenBrowserExternally => CommittedBrowserHttps() != null;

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
    // Agent controls are hidden in the beta; beta never grants control (see BrowserControlAvailable).
    public bool ShowBrowserAgentControls => !browserBeta && ShowingBrowserPreview;
    public bool CanCloseBrowser => ShowingBrowserPreview;

    private BrowserState? ActiveBrowserState() =>
        ActiveBrowserTab() is { } tab && Selected is { } chat ? browsers?.State(chat.Id, tab) : null;

    internal static string Origin(Uri url) =>
        $"{url.Scheme}://{url.IdnHost}{(url.IsDefaultPort ? "" : ":" + url.Port)}";

    /// Explicit internal entry point for a simulated HTTPS preview. Not wired to links.
    internal PreviewTab? OpenSimulatedBrowserPreview(string target)
    {
        CancelMarkdownLinkRequest();
        return OpenBrowserPreview(target);
    }

    // Shared by the simulated entry point and beta link routing. Only validated HTTPS
    // with a valid origin; never generated pages, files or other schemes.
    private PreviewTab? OpenBrowserPreview(string target)
    {
        if (browsers == null || Selected is not { } chat || ChangingChat || lifetime.IsCancellationRequested ||
            TryGetHttpsLink(target) is not { } url || BrowserRoute.Origin(url) == null) return null;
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
        !browserBeta && !ChangingChat && !lifetime.IsCancellationRequested && ActiveBrowserTab() is { } tab &&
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

    /// Back (1), forward (2) or reload (3) for the visible tab, through IBrowserNavigation.
    internal bool CommandBrowser(int action)
    {
        if (!BrowserCommand.Valid(action) || ActiveBrowserTab() is not { } tab || Selected is not { } chat ||
            browsers == null) return false;
        return browsers.Command(chat.Id, tab, action);
    }

    public void BrowserBack() => CommandBrowser(BrowserCommand.Back);
    public void BrowserForward() => CommandBrowser(BrowserCommand.Forward);
    public void BrowserReload() => CommandBrowser(BrowserCommand.Reload);

    /// Explicit user action: open the committed HTTPS page in the system browser.
    public async Task OpenBrowserExternallyAsync()
    {
        if (CommittedBrowserHttps() is not { } url) return;
        try { await MarkdownLinkOpener(url); }
        catch (Exception error) when (error is InvalidOperationException or
            System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            ReportStatus("Could not open the page in your browser.");
        }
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
        Changed(nameof(ShowBrowserAgentControls));
        Changed(nameof(ShowBrowserBetaWarning));
        Changed(nameof(BrowserBetaWarning));
        Changed(nameof(ShowBrowserNavigation));
        Changed(nameof(CanGoBackBrowser));
        Changed(nameof(CanGoForwardBrowser));
        Changed(nameof(CanReloadBrowser));
        Changed(nameof(CanOpenBrowserExternally));
        Changed(nameof(BrowserView));
    }
}
