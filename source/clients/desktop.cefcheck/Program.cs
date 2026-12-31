using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

internal class Probe : Application
{
    [DllImport("probe")] static extern void probe_prepare();
    [DllImport("probe")] static extern int probe_start_view(nint view, string profile, Action closed);
    [DllImport("probe")] static extern int probe_verify_pane(double headerBottom);
    [DllImport("probe")] static extern void probe_detach_view();
    [DllImport("probe")] static extern int probe_pump(int close);
    [DllImport("probe")] static extern void probe_shutdown();
    [DllImport("probe")] static extern int probe_can_close();
    [DllImport("probe")] static extern int probe_run_save_dialog();
    [DllImport("probe")] static extern int probe_dialog_state();

    // Interactive-only save-dialog cancellation check. A returned file is
    // never opened, read, written or logged; selecting one fails the check.
    static async Task<bool> AvaloniaSaveCanceled(Window window)
    {
        var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Cancel this save dialog",
            FileTypeChoices =
            [
                new FilePickerFileType("Text files") { Patterns = ["*.txt"] },
                new FilePickerFileType("PNG images") { Patterns = ["*.png"] },
            ],
        });
        if (file is null) { Console.WriteLine("Avalonia dialog canceled"); return true; }
        file.Dispose();
        Console.Error.WriteLine("Avalonia dialog selection rejected; cancel is required");
        return false;
    }

    static bool TestDesktopActive()
    {
        using var stat = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            "/usr/bin/stat", "-f %Su /dev/console") { UseShellExecute = false, RedirectStandardOutput = true });
        var owner = stat.StandardOutput.ReadToEnd().Trim();
        stat.WaitForExit();
        return stat.ExitCode == 0 && owner == "cercanotest";
    }

    [STAThread]
    public static int Main()
    {
        // A disposable profile alone does not isolate the macOS login Keychain.
        if (!OperatingSystem.IsMacOS() || Environment.UserName != "cercanotest" ||
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) != "/Users/cercanotest" ||
            !TestDesktopActive())
        {
            Console.Error.WriteLine("Use the dedicated cercanotest desktop session.");
            return 77;
        }
        // Test-only manual interaction mode: PROBE_INPUT=1 keeps the local fixture
        // open up to 90 s for keyboard, composition, pointer, scroll, resize and
        // focus checks. Closing the window ends the check early. Typed contents
        // are never read or logged.
        var inputMode = Environment.GetEnvironmentVariable("PROBE_INPUT");
        if (inputMode is not null and not "1") { Console.Error.WriteLine("PROBE_INPUT must be 1 or unset."); return 2; }
        bool interactive = inputMode == "1";
        if (interactive && Environment.GetEnvironmentVariable("PROBE_TLS_PORT") is not null)
        { Console.Error.WriteLine("PROBE_INPUT cannot be combined with PROBE_TLS_PORT."); return 2; }
        var closeAfter = interactive ? 90 : 8;
        var profile = Directory.CreateTempSubdirectory("cef-check-");
        probe_prepare();
        AppBuilder.Configure<Probe>().UsePlatformDetect().SetupWithoutStarting();
        Current.Styles.Add(new FluentTheme());
        var window = new Window
        {
            Title = interactive ? "Local Chromium input check (closes after 90 s)" : "Local Chromium check",
            Width = 720, Height = 480, CanResize = true,
        };
        // Trusted application header outside page content. Fixed label: this probe
        // only ever shows the isolated local fixture, never a website.
        var header = new Border
        {
            Height = 40, Padding = new Thickness(12, 0), Background = Avalonia.Media.Brushes.LightGray,
            Child = new TextBlock { Text = "Isolated local fixture", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center },
        };
        DockPanel.SetDock(header, Dock.Top);
        var pane = new ProbeView();
        window.Content = new DockPanel { LastChildFill = true, Children = { header, pane } };
        bool closing = false, closed = false, started = false, detached = false;
        window.Closing += (_, e) => { closing = true; e.Cancel = started && !closed && probe_can_close() == 0; Console.WriteLine($"cancel={e.Cancel}"); };
        window.Closed += (_, _) => Console.WriteLine("Window closed");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(closeAfter + 12));
        Action onClose = () => { closed = true; timeout.Cancel(); };
        // Stop native use of the view before Avalonia destroys it; the browser
        // keeps it retained until OnBeforeClose and never touches it again.
        pane.Detaching += () => { detached = true; if (started) probe_detach_view(); };
        window.Show();

        if (interactive) Console.WriteLine($"Manual input mode: close the window or wait {closeAfter} s");
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        bool loaded = false;
        // Dialog check: 0 not started, 1 Avalonia open, 2 Chromium open, 3 passed, -1 failed.
        int dialogs = 0;
        bool paneAttached = false, startFailed = false, reportedFollowup = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += async (_, _) => {
            if (!started)
            {
                // Start only on a dispatcher tick after the real NSView is attached and laid out.
                if (closing || detached || elapsed.Elapsed.TotalSeconds >= 5) { timeout.Cancel(); return; }
                if (pane.AttachedHandle == 0 || !pane.IsArrangeValid || pane.Bounds.Width < 1 || pane.Bounds.Height < 1) return;
                started = true;
                if (probe_start_view(pane.AttachedHandle, profile.FullName, onClose) != 1)
                {
                    startFailed = true; closing = true; timeout.Cancel(); return;
                }
                // Diagnostic: distinguish a missing second timer tick from a
                // first CEF pump that never returns. Keep the normal cadence.
                Console.Error.WriteLine("Probe: startup returned to Avalonia");
                probe_pump(0);
                return;
            }
            if (!reportedFollowup)
            {
                reportedFollowup = true;
                Console.Error.WriteLine("Probe: next Avalonia timer tick");
            }
            if (!paneAttached && header.TranslatePoint(new Point(0, header.Bounds.Height), window) is { } bottom &&
                probe_verify_pane(bottom.Y) == 1) paneAttached = true;
            int state = probe_pump(closing || dialogs < 0 || elapsed.Elapsed.TotalSeconds >= closeAfter ? 1 : 0);
            if (state == 1 && !loaded && paneAttached) { loaded = true; Console.WriteLine("Fixture loaded"); }
            if (interactive && loaded && state == 1 && !closing && dialogs == 0)
            {
                dialogs = 1;
                Console.WriteLine("Dialog check: press Cancel in the Avalonia save dialog");
                bool ok;
                try { ok = await AvaloniaSaveCanceled(window); }
                catch (Exception ex) { Console.Error.WriteLine($"Avalonia dialog failed: {ex.GetType().Name}"); ok = false; }
                if (!ok || closing) { dialogs = -1; return; }
                Console.WriteLine("Dialog check: press Cancel in the Chromium save dialog");
                dialogs = probe_run_save_dialog() == 1 ? 2 : -1;
                if (dialogs < 0) Console.Error.WriteLine("Chromium dialog failed to open");
            }
            else if (dialogs == 2)
            {
                int d = probe_dialog_state();
                if (d == 2) { dialogs = 3; Console.WriteLine("Dialog check passed; continue manual input checks"); }
                else if (d == 3) dialogs = -1;
            }
        };
        timer.Start();
        Dispatcher.UIThread.MainLoop(timeout.Token);
        GC.KeepAlive(onClose);
        timer.Stop();
        if (startFailed) throw new InvalidOperationException("Browser startup failed (probe_start_view)");
        if (!started) { if (window.IsVisible) window.Close(); profile.Delete(true); Console.Error.WriteLine("Pane never attached; browser not started"); return 1; }
        if (!closed) throw new TimeoutException("Browser did not close");
        probe_shutdown();
        if (window.IsVisible) window.Close();
        profile.Delete(true);
        if (interactive && dialogs != 3) { Console.Error.WriteLine("Dialog cancellation check did not pass"); return 1; }
        return loaded ? 0 : 1;
    }
}
