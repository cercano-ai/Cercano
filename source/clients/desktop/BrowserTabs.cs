namespace Cercano.Desktop;

internal enum BrowserState { Loading, Ready, Failed, Crashed }

// All calls, including reports, run on the UI thread. The adapter must enforce
// request policy independently for each navigation, redirect and subresource.
internal interface IBrowserSurface : IDisposable
{
    void SetVisible(bool visible);
    void Navigate(Uri destination, Action<BrowserState> report);

    // committed reports the URL the engine actually committed (after redirects),
    // never the requested one. Surfaces that cannot report it show no origin.
    void Navigate(Uri destination, Action<BrowserState> report, Action<Uri> committed) => Navigate(destination, report);

    // Optional content control hosted below the trusted header. Null hosts nothing.
    Avalonia.Controls.Control? View => null;
}

// Optional engine history/reload commands, implemented by a surface. Actions:
// 1 back, 2 forward, 3 reload. Results arrive through the latest Navigate callbacks
// (report/committed) of the current navigation; the surface must not invent a URL.
internal interface IBrowserNavigation
{
    void Command(int action);
}

// Optional surface capability: renders one generated local preview. The surface must serve
// only what policy.Evaluate allows (entry at policy.EntryUrl, a synthetic .invalid origin)
// and must never fall back to IBrowserSurface.Navigate, the filesystem or the network origin.
// BrowserTabs owns the policy; the surface must not dispose or retain it past its own Dispose.
internal interface IHtmlPreviewSurface
{
    void NavigateHtml(GeneratedPreviewPolicy policy, Action<BrowserState> report);
}

internal static class BrowserCommand
{
    internal const int Back = 1, Forward = 2, Reload = 3;
    internal static bool Valid(int action) => action is Back or Forward or Reload;
}

/// Owns browser resources, not the workspace's tab list. Selecting an ordinary
/// tab only hides the browser. Only explicit Open and Retry can start one.
internal sealed class BrowserTabs(Func<string, PreviewTab, IBrowserSurface> create, string host = "desktop",
    string? epoch = null) : IDisposable
{
    private readonly string epoch = string.IsNullOrWhiteSpace(epoch) ? Guid.NewGuid().ToString("N") : epoch;

    private sealed class Entry(string chat, PreviewTab tab, Uri destination)
    {
        public readonly string Chat = chat;
        public readonly PreviewTab Tab = tab;
        public Uri Destination = destination;
        public IBrowserSurface? Surface;
        public BrowserState State = BrowserState.Loading;
        public long Generation;
        // Increments on every navigation and commit; the binding's navigation value.
        public long Document;
        public Uri? Committed;
        public BrowserControlLease? Lease;
        // One temporary session per live surface; disposed with it.
        public TemporaryBrowserSession? Session;
        // Generated local preview: owned here across retries, disposed at close/teardown.
        // Such entries never use Navigate, history commands, commits, origins or agent control.
        public GeneratedPreviewPolicy? Policy;
    }

    private readonly Dictionary<PreviewTab, Entry> entries = new();
    private Entry? visible;
    private bool disposed;

    /// Raised on the UI thread after any state, origin or control change.
    internal event Action? Changed;
    private void Notify() => Changed?.Invoke();

    private Entry? Find(string chat, PreviewTab? tab) =>
        tab != null && entries.TryGetValue(tab, out var entry) && entry.Chat == chat ? entry : null;

    internal BrowserState? State(string chat, PreviewTab tab) => Find(chat, tab)?.State;

    /// True for a generated local preview tab (synthetic origin, no network origin).
    internal bool IsLocalPreview(string chat, PreviewTab tab) => Find(chat, tab)?.Policy != null;

    /// The actual committed page URL for a live surface; null before commit and after release.
    internal Uri? Committed(string chat, PreviewTab tab) => Find(chat, tab) is { Surface: not null } entry ? entry.Committed : null;

    /// The content control for the visible tab's live, healthy surface; null otherwise.
    internal Avalonia.Controls.Control? View(string chat, PreviewTab tab)
    {
        if (disposed || Find(chat, tab) is not { Surface: { } surface } entry || entry != visible ||
            entry.State is BrowserState.Failed or BrowserState.Crashed) return null;
        try { return surface.View; }
        catch (Exception) { return null; }
    }

    /// True when the visible tab has a live, healthy surface that supports history commands.
    internal bool CanNavigate(string chat, PreviewTab tab) =>
        !disposed && Find(chat, tab) is { Policy: null, Surface: IBrowserNavigation, State: BrowserState.Loading or BrowserState.Ready } entry &&
        entry == visible;

    /// Sends back (1), forward (2) or reload (3) to the visible tab's surface. Any
    /// agent lease ends, the committed origin clears until the engine commits again.
    internal bool Command(string chat, PreviewTab tab, int action)
    {
        if (!BrowserCommand.Valid(action) || !CanNavigate(chat, tab) ||
            Find(chat, tab) is not { Surface: IBrowserNavigation navigation } entry) return false;
        Revoke(entry);
        entry.Document++;
        entry.Committed = null;
        entry.State = BrowserState.Loading;
        try { navigation.Command(action); }
        catch (Exception)
        {
            Fail(entry, BrowserState.Failed);
            Notify();
            return false;
        }
        Notify();
        return true;
    }

    internal bool AgentControls(string chat, PreviewTab tab) => Find(chat, tab)?.Lease is { Active: true };

    // The trusted binding for the visible, ready tab's current committed HTTPS origin,
    // navigation and live session. Null when any part is missing.
    internal BrowserTarget? Target(string chat, PreviewTab tab, string taskId)
    {
        if (disposed || string.IsNullOrWhiteSpace(taskId) || Find(chat, tab) is not { Policy: null } entry || entry != visible ||
            entry is not { Surface: not null, State: BrowserState.Ready, Committed: { } committed, Session: { } session } ||
            session.Lifetime.IsCancellationRequested || session.Owner.Conversation != chat ||
            BrowserRoute.Origin(committed) is not { } origin) return null;
        return new BrowserTarget(session.Owner, taskId, tab, session, origin, entry.Document);
    }

    /// Records an agent control lease bound to the current target of one visible, ready tab.
    /// Rejects stale or mismatched bindings and a second active controller. Rejection leaves the lease untouched.
    internal bool Grant(string chat, PreviewTab tab, BrowserControlLease lease)
    {
        var entry = Find(chat, tab);
        var target = lease.Target;
        if (!lease.Active || entry == null || entry.Lease is { Active: true } ||
            Target(chat, tab, target.TaskId) is not { } current || !BrowserControlLease.Matches(target, current) ||
            !ReferenceEquals(target.Tab, tab) || !ReferenceEquals(target.Session, entry.Session))
            return false;
        entry.Lease = lease;
        Notify();
        return true;
    }

    /// The user takes the tab back: the agent lease is revoked immediately.
    internal void TakeControl(string chat, PreviewTab tab)
    {
        if (Find(chat, tab) is not { } entry) return;
        Revoke(entry);
        Notify();
    }

    private static void Revoke(Entry entry)
    {
        var lease = entry.Lease;
        entry.Lease = null;
        try { lease?.Revoke(); }
        catch (Exception) { System.Diagnostics.Trace.TraceWarning("Browser control revocation failed."); }
    }

    internal void Select(string chat, PreviewTab? tab)
    {
        Entry? next = null;
        if (tab != null && entries.TryGetValue(tab, out next) && next.Chat != chat) return;
        if (next == visible) return;
        var old = visible;
        visible = next;
        if (old != null) Show(old, false);
        if (next != null && next == visible) Show(next, true);
    }

    private void Show(Entry entry, bool show)
    {
        // Control is only for the visible tab; hiding or switching ends it.
        if (!show && entry.Lease != null)
        {
            Revoke(entry);
            Notify();
        }
        try { entry.Surface?.SetVisible(show); }
        catch (Exception)
        {
            Fail(entry, BrowserState.Failed);
            Notify();
        }
    }

    internal void Open(string chat, PreviewTab tab, Uri destination)
    {
        if (disposed || string.IsNullOrWhiteSpace(chat)) return;
        if (entries.ContainsKey(tab))
        {
            if (Find(chat, tab) != null) Select(chat, tab);
            return;
        }
        var entry = new Entry(chat, tab, destination);
        entries.Add(tab, entry);
        Select(chat, tab);
        Start(entry);
        Notify();
    }

    /// Opens a generated local preview. Takes ownership of policy in every case: it is disposed
    /// here when refused, otherwise kept through retries and disposed at Close or Dispose.
    internal bool OpenHtml(string chat, PreviewTab tab, GeneratedPreviewPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (disposed || string.IsNullOrWhiteSpace(chat) || entries.ContainsKey(tab) || policy.IsDisposed ||
            !Uri.TryCreate(policy.EntryUrl, UriKind.Absolute, out var entryUrl))
        {
            policy.Dispose();
            return false;
        }
        var entry = new Entry(chat, tab, entryUrl) { Policy = policy };
        entries.Add(tab, entry);
        Select(chat, tab);
        Start(entry);
        Notify();
        return true;
    }

    internal void Retry(string chat, PreviewTab tab)
    {
        if (Find(chat, tab) is { State: BrowserState.Failed or BrowserState.Crashed } entry && entry == visible)
        {
            Start(entry);
            Notify();
        }
    }

    private void Start(Entry entry)
    {
        entry.State = BrowserState.Loading;
        try
        {
            var surface = create(entry.Chat, entry.Tab);
            if (Find(entry.Chat, entry.Tab) != entry)
            {
                surface.Dispose();
                return;
            }
            entry.Surface = surface;
            entry.Session = new TemporaryBrowserSession(new BrowserOwner(entry.Chat, host, epoch));
            Show(entry, visible == entry);
            if (entry.Policy != null) NavigateHtml(entry);
            else Navigate(entry.Chat, entry.Tab, entry.Destination);
        }
        catch (Exception) { Fail(entry, BrowserState.Failed); }
    }

    // Local previews only go through IHtmlPreviewSurface; a surface without it fails closed.
    private void NavigateHtml(Entry entry)
    {
        if (entry is not { Surface: { } surface, Policy: { } policy }) return;
        var generation = ++entry.Generation;
        entry.Document++;
        entry.Committed = null;
        entry.State = BrowserState.Loading;
        void Report(BrowserState state)
        {
            if (entry.Generation != generation) return;
            if (state is BrowserState.Crashed or BrowserState.Failed) Fail(entry, state);
            else entry.State = state;
            Notify();
        }
        if (surface is not IHtmlPreviewSurface html || policy.IsDisposed)
        {
            Report(BrowserState.Failed);
            return;
        }
        try { html.NavigateHtml(policy, Report); }
        catch (Exception) { Report(BrowserState.Failed); }
        Notify();
    }

    internal void Navigate(string chat, PreviewTab tab, Uri destination)
    {
        // Generated local previews never take ordinary navigation.
        if (Find(chat, tab) is not { Surface: { } surface, Policy: null } entry) return;
        // A new navigation ends control bound to the previous one.
        Revoke(entry);
        var generation = ++entry.Generation;
        entry.Document++;
        entry.Destination = destination;
        entry.Committed = null;
        entry.State = BrowserState.Loading;
        void Report(BrowserState state)
        {
            if (entry.Generation != generation) return;
            if (state is BrowserState.Crashed or BrowserState.Failed) Fail(entry, state);
            else
            {
                if (state != BrowserState.Ready) Revoke(entry);
                entry.State = state;
            }
            Notify();
        }
        void Commit(Uri url)
        {
            if (entry.Generation != generation || !url.IsAbsoluteUri) return;
            // Any later commit (including a redirect) is a different document.
            Revoke(entry);
            entry.Document++;
            entry.Committed = url;
            // Control waits for this document to report Ready.
            entry.State = BrowserState.Loading;
            Notify();
        }
        try { surface.Navigate(destination, Report, Commit); }
        catch (Exception) { Report(BrowserState.Failed); }
        Notify();
    }

    private static void Fail(Entry entry, BrowserState state)
    {
        entry.State = state;
        Release(entry);
    }

    private static void Release(Entry entry)
    {
        // Invalidate callbacks before Dispose, which may itself report a crash.
        entry.Generation++;
        entry.Committed = null;
        // Session loss ends any agent control; grants never survive a surface.
        Revoke(entry);
        var session = entry.Session;
        entry.Session = null;
        session?.Dispose();
        var surface = entry.Surface;
        entry.Surface = null;
        try { surface?.Dispose(); }
        catch (Exception) { System.Diagnostics.Trace.TraceWarning("Browser cleanup failed."); }
    }

    internal void Close(string chat, PreviewTab tab)
    {
        if (Find(chat, tab) is not { } entry) return;
        entries.Remove(tab);
        if (visible == entry) visible = null;
        Release(entry);
        DisposePolicy(entry);
        Notify();
    }

    // After Release, so the surface is gone before the policy it serves from ends.
    private static void DisposePolicy(Entry entry)
    {
        var policy = entry.Policy;
        entry.Policy = null;
        policy?.Dispose();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        var remaining = entries.Values.ToArray();
        entries.Clear();
        visible = null;
        foreach (var entry in remaining)
        {
            Release(entry);
            DisposePolicy(entry);
        }
    }
}
