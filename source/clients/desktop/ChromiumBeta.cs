#if CERCANO_CHROMIUM_BETA
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Cercano.Desktop;

// All entry points and browser callbacks are serialized on the desktop UI thread.
internal static class ChromiumBeta
{
    private const string Library = "CercanoChromium";
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void BrowserEvent(int id, int kind, nint url);
    [DllImport(Library)] private static extern int beta_prepare();
    [DllImport(Library)] private static extern int beta_init([MarshalAs(UnmanagedType.LPUTF8Str)] string profile);
    [DllImport(Library)] private static extern int beta_create(int id, nint view, [MarshalAs(UnmanagedType.LPUTF8Str)] string url, BrowserEvent callback);
    [DllImport(Library)] private static extern int beta_create_html(int id, nint view,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string url, [In] byte[] html, int length, BrowserEvent callback);
    [DllImport(Library)] private static extern void beta_attach(int id, nint view);
    [DllImport(Library)] private static extern void beta_close(int id);
    [DllImport(Library)] private static extern void beta_command(int id, int action);
    [DllImport(Library)] private static extern void beta_pump();
    [DllImport(Library)] private static extern int beta_shutdown();

    private static readonly Dictionary<int, Surface> live = new();
    private static readonly BrowserEvent callback = Receive;
    private static DispatcherTimer? pump;
    private static DirectoryInfo? profile;
    private static bool prepared, stopping;
    private static int serial;

    internal static void Prepare()
    {
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64) return;
        try { prepared = beta_prepare() == 1; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { Trace.TraceWarning("Chromium beta library unavailable."); }
    }

    internal static void Connect(WorkspaceViewModel model)
    {
        if (!prepared || stopping) return;
        var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
        if (ChromiumCheckSession.Requested(args) &&
            (!ChromiumCheckSession.ValidArgs(args) ||
             Environment.GetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS") != "1")) return;
        // Register CEF run-loop observers before Avalonia enters the Mac event
        // loop. Individual browser views still wait for an explicit link click.
        try { if (!Start()) return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EntryPointNotFoundException)
        { Trace.TraceWarning("Chromium beta initialization failed."); return; }
        model.BrowserBeta = true;
        model.Browsers = new BrowserTabs((_, _) => new Surface());
    }

    private static bool Start()
    {
        if (stopping || !prepared) return false;
        if (pump != null) return true;
        if (profile != null) return false; // Never reinitialize a failed native runtime.
        profile = Directory.CreateTempSubdirectory("cercano-beta-");
        if (beta_init(profile.FullName) != 1) return false;
        pump = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        pump.Tick += (_, _) => beta_pump();
        pump.Start();
        return true;
    }

    internal static void Shutdown()
    {
        if (stopping) return;
        stopping = true;
        if (pump == null) return;
        pump.Stop();
        foreach (var surface in live.Values.ToArray()) surface.Dispose();
        var elapsed = Stopwatch.StartNew();
        while (beta_shutdown() != 1)
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(10))
            {
                Trace.TraceError("Chromium did not confirm shutdown; retaining temporary profile.");
                return;
            }
            beta_pump();
            Thread.Sleep(5);
        }
        try { profile?.Delete(recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Trace.TraceWarning("Chromium temporary profile cleanup failed."); }
    }

    // Copy the borrowed string immediately. Do not change the control tree inside CEF.
    private static void Receive(int id, int kind, nint url)
    {
        var address = kind == 4 ? Marshal.PtrToStringUTF8(url) : null;
        Dispatcher.UIThread.Post(() =>
        {
            if (!live.TryGetValue(id, out var surface)) return;
            surface.OnEvent(kind, address);
        });
    }

    private sealed class Surface : NativeControlHost, IBrowserSurface, IBrowserNavigation, IHtmlPreviewSurface
    {
        private nint handle;
        private int id;
        private bool shown, disposed, queued;
        private Uri? pending;
        private GeneratedPreviewPolicy? localPage;
        private Action<BrowserState>? report;
        private Action<Uri>? commit;
        public Control View => this;

        public Surface() => SizeChanged += (_, _) => Schedule();

        protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
        {
            var child = base.CreateNativeControlCore(parent);
            handle = child.HandleDescriptor == "NSView" ? child.Handle : 0;
            Schedule();
            return child;
        }

        protected override void DestroyNativeControlCore(IPlatformHandle control)
        {
            if (id != 0) beta_attach(id, 0);
            handle = 0;
            base.DestroyNativeControlCore(control);
        }

        public void SetVisible(bool visible)
        {
            shown = visible;
            if (!visible && id != 0) beta_attach(id, 0);
            if (visible) Schedule();
        }

        public void Navigate(Uri destination, Action<BrowserState> changed) => Navigate(destination, changed, _ => { });
        public void Navigate(Uri destination, Action<BrowserState> changed, Action<Uri> committed)
        {
            if (disposed || BrowserRoute.Origin(destination) == null) throw new InvalidOperationException();
            Release();
            localPage = null;
            pending = destination;
            report = changed;
            commit = committed;
            Schedule();
        }

        public void NavigateHtml(GeneratedPreviewPolicy policy, Action<BrowserState> changed)
        {
            if (disposed || policy.IsDisposed) throw new InvalidOperationException();
            Release();
            pending = null;
            localPage = policy;
            report = changed;
            commit = null;
            Schedule();
        }

        private bool CreatePage()
        {
            if (localPage == null)
                return pending != null && beta_create(id, handle, pending.AbsoluteUri, callback) == 1;

            var entry = localPage.EntryUrl;
            var decision = localPage.Evaluate(entry, "GET", PreviewRequestKind.Document, null);
            if (decision.Kind != PreviewDecisionKind.ServeLocal || decision.Resource?.MimeType != "text/html")
                return false;
            var bytes = decision.Resource.GetContent();
            return beta_create_html(id, handle, entry, bytes, bytes.Length, callback) == 1;
        }

        private void Schedule()
        {
            if (queued || disposed) return;
            queued = true;
            Dispatcher.UIThread.Post(() =>
            {
                queued = false;
                if (disposed || !shown || stopping || handle == 0 || Bounds.Width < 1 || Bounds.Height < 1) return;
                if (id != 0) { beta_attach(id, handle); return; }
                if (pending == null && localPage == null) return;
                try
                {
                    if (Start())
                    {
                        id = checked(++serial);
                        live.Add(id, this);
                        if (CreatePage())
                        {
                            pending = null;
                            return;
                        }
                        live.Remove(id);
                        id = 0;
                    }
                }
                catch (Exception) { Trace.TraceWarning("Browser initialization failed."); }
                report?.Invoke(BrowserState.Failed);
            }, DispatcherPriority.Background);
        }

        internal void OnEvent(int kind, string? address)
        {
            if (kind == 4 && Uri.TryCreate(address, UriKind.Absolute, out var uri) && BrowserRoute.Origin(uri) != null)
            {
                commit?.Invoke(uri);
                return;
            }
            report?.Invoke(kind switch
            {
                0 => BrowserState.Loading,
                1 => BrowserState.Ready,
                3 => BrowserState.Crashed,
                _ => BrowserState.Failed,
            });
        }

        public void Command(int action)
        {
            if (localPage == null && shown && id != 0 && action is >= 1 and <= 3) beta_command(id, action);
        }

        private void Release()
        {
            if (id == 0) return;
            var previous = id;
            id = 0;
            live.Remove(previous);
            beta_close(previous);
        }

        public void Dispose()
        {
            disposed = true;
            localPage = null;
            pending = null;
            report = null;
            commit = null;
            Release();
        }
    }
}
#endif
