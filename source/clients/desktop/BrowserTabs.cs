namespace Cercano.Desktop;

internal enum BrowserState { Loading, Ready, Failed, Crashed }

// All calls, including reports, run on the UI thread. The adapter must enforce
// request policy independently for each navigation, redirect and subresource.
internal interface IBrowserSurface : IDisposable
{
    void SetVisible(bool visible);
    void Navigate(Uri destination, Action<BrowserState> report);
}

/// Owns browser resources, not the workspace's tab list. Selecting an ordinary
/// tab only hides the browser. Only explicit Open and Retry can start one.
internal sealed class BrowserTabs(Func<string, PreviewTab, IBrowserSurface> create) : IDisposable
{
    private sealed class Entry(string chat, PreviewTab tab, Uri destination)
    {
        public readonly string Chat = chat;
        public readonly PreviewTab Tab = tab;
        public Uri Destination = destination;
        public IBrowserSurface? Surface;
        public BrowserState State = BrowserState.Loading;
        public long Generation;
    }

    private readonly Dictionary<PreviewTab, Entry> entries = new();
    private Entry? visible;
    private bool disposed;

    private Entry? Find(string chat, PreviewTab? tab) =>
        tab != null && entries.TryGetValue(tab, out var entry) && entry.Chat == chat ? entry : null;

    internal BrowserState? State(string chat, PreviewTab tab) => Find(chat, tab)?.State;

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

    private static void Show(Entry entry, bool show)
    {
        try { entry.Surface?.SetVisible(show); }
        catch (Exception) { Fail(entry, BrowserState.Failed); }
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
    }

    internal void Retry(string chat, PreviewTab tab)
    {
        if (Find(chat, tab) is { State: BrowserState.Failed or BrowserState.Crashed } entry && entry == visible)
            Start(entry);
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
            Show(entry, visible == entry);
            Navigate(entry.Chat, entry.Tab, entry.Destination);
        }
        catch (Exception) { Fail(entry, BrowserState.Failed); }
    }

    internal void Navigate(string chat, PreviewTab tab, Uri destination)
    {
        if (Find(chat, tab) is not { Surface: { } surface } entry) return;
        var generation = ++entry.Generation;
        entry.Destination = destination;
        entry.State = BrowserState.Loading;
        void Report(BrowserState state)
        {
            if (entry.Generation != generation) return;
            if (state is BrowserState.Crashed or BrowserState.Failed) Fail(entry, state);
            else entry.State = state;
        }
        try { surface.Navigate(destination, Report); }
        catch (Exception) { Report(BrowserState.Failed); }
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
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        var remaining = entries.Values.ToArray();
        entries.Clear();
        visible = null;
        foreach (var entry in remaining) Release(entry);
    }
}
