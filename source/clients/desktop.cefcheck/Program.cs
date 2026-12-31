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
    [DllImport("probe")] static extern int probe_create_pending();
    [DllImport("probe")] static extern void probe_set_load_start(Action callback);
    [DllImport("probe")] static extern int probe_load_phase();
    [DllImport("probe")] static extern int probe_stage_counts(int[] values, int length);

    // Test-only close-stage callback; rooted for the process lifetime.
    static Action loadStartHook;

    // Native counters: created, OnBeforeClose, close calls, main-frame load
    // starts, attach failures, close-pending-before-creation.
    static int[] StageCounts()
    {
        var values = new int[6];
        return probe_stage_counts(values, values.Length) == values.Length ? values : new int[6];
    }

    static void Phase(string name) => Console.Error.WriteLine($"Phase: {name}");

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

    [System.Runtime.InteropServices.DllImport("probe")]
    static extern int probe_recovered();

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
        // Test-only early-close modes (PROBE_CLOSE_STAGE):
        //   creating: request window close after creation is accepted, before the first pump.
        //   loading:  request window close from the first main-frame OnLoadStart, before OnLoadEnd.
        //   timeout:  after native OnBeforeClose, suppress the managed confirmation; exit 3
        //             without CefShutdown and leave the temporary profile for the runner.
        var stage = Environment.GetEnvironmentVariable("PROBE_CLOSE_STAGE");
        if (stage is not null and not ("creating" or "loading" or "timeout"))
        { Console.Error.WriteLine("PROBE_CLOSE_STAGE must be creating, loading, timeout or unset."); return 2; }
        if (stage is not null && interactive)
        { Console.Error.WriteLine("PROBE_CLOSE_STAGE cannot be combined with PROBE_INPUT."); return 2; }
        var recovery = Environment.GetEnvironmentVariable("PROBE_RECOVERY");
        if (recovery != null && (recovery != "1" || !Console.IsInputRedirected || interactive || stage != null ||
            Environment.GetEnvironmentVariable("PROBE_TLS_PORT") != null)) return 2;
        var closeAfter = interactive ? 90 : recovery != null ? 30 : 8;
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
        Control body = pane;
        if (interactive)
        {
            window.MinWidth = 480;
            window.MinHeight = 300;
            var placeholder = new TextBlock
            {
                Text = "Browser hidden — no page should be visible",
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                IsVisible = false,
            };
            body = new Grid { Children = { pane, placeholder } };
            var toggle = new Button { Content = "Hide page" };
            toggle.Click += (_, _) =>
            {
                pane.IsVisible = !pane.IsVisible;
                placeholder.IsVisible = !pane.IsVisible;
                toggle.Content = pane.IsVisible ? "Hide page" : "Show page";
                Phase(pane.IsVisible ? "show-requested" : "hide-requested");
            };
            var overlay = new Flyout
            {
                Placement = PlacementMode.Bottom,
                Content = new TextBlock { Text = "This panel must appear above the page.\nPress Escape to dismiss." },
            };
            overlay.Opened += (_, _) => Phase("overlay-opened");
            overlay.Closed += (_, _) => Phase("overlay-closed");
            var label = header.Child;
            header.Child = null;
            header.Child = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 12,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Children = { label, toggle, new Button { Content = "Overlay", Flyout = overlay } },
            };
            void LogScale() => Console.WriteLine($"Display scale: {window.RenderScaling}");
            window.Opened += (_, _) => LogScale();
            window.ScalingChanged += (_, _) => LogScale();
        }
        window.Content = new DockPanel { LastChildFill = true, Children = { header, body } };
        bool closing = false, closed = false, started = false, detached = false;
        // Keep the window (and so the supplied NSView) alive while creation is
        // pending: CEF holds it as the pending parent until OnAfterCreated.
        window.Closing += (_, e) => {
            closing = true;
            e.Cancel = started && !closed && (probe_create_pending() == 1 || probe_can_close() == 0);
            Console.WriteLine($"cancel={e.Cancel}");
        };
        bool windowClosed = false;
        int closeTicks = 0;
        void TraceClose(string point)
        {
            if (recovery == null) return;
            var counts = StageCounts();
            Console.Error.WriteLine($"Shutdown: {point} ticks={closeTicks} windowClosed={windowClosed} detached={detached} closeCalls={counts[2]} beforeClose={counts[1]} confirmed={closed}");
        }
        window.Closed += (_, _) => {
            windowClosed = true;
            Console.WriteLine("Window closed");
            TraceClose("window closed");
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(closeAfter + 12));
        // Stage bookkeeping: the request must occur in the matching phase.
        bool stageRequested = false, stageMatched = false, lateTrigger = false, suppressed = false;
        Action onClose = () => {
            if (stage == "timeout")
            {
                // Native close happened; simulate the confirmation never arriving.
                suppressed = true;
                Phase("managed-close-confirmation-suppressed");
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                return;
            }
            Phase("managed-close-confirmed");
            closed = true; timeout.Cancel();
        };
        if (stage == "loading")
        {
            loadStartHook = () => {
                // Called synchronously from native OnLoadStart (main frame).
                bool inLoad = probe_load_phase() == 1;
                if (stageRequested || closing || !inLoad)
                {
                    lateTrigger = true;
                    Phase("loading-trigger-rejected");
                    return;
                }
                stageRequested = true;
                stageMatched = true;
                Phase("managed-close-request (loading)");
                window.Close();
            };
            probe_set_load_start(loadStartHook);
        }
        // Stop native use of the view before Avalonia destroys it; detach
        // requests browser close and releases the native reference to it.
        pane.Detaching += () => {
            detached = true;
            if (started) probe_detach_view();
            TraceClose("detach returned");
        };
        window.Show();
        // Isolate startup order: create the browser before entering the
        // dispatcher loop, as in the successful whole-window probe.
        window.UpdateLayout();
        // NativeControlHost queues the NSView resize. Layout alone leaves it
        // at 0 x 0, which probe_start_view rejects before loading Chromium.
        Dispatcher.UIThread.RunJobs();
        if (closing || detached || pane.AttachedHandle == 0 || !pane.IsArrangeValid ||
            pane.Bounds.Width < 1 || pane.Bounds.Height < 1)
        {
            Console.Error.WriteLine("Pane not ready before dispatcher startup");
            if (window.IsVisible) window.Close();
            profile.Delete(true);
            return 1;
        }
        started = true;
        Console.Error.WriteLine("Probe: starting before dispatcher loop");
        if (probe_start_view(pane.AttachedHandle, profile.FullName, onClose) != 1)
            throw new InvalidOperationException("Browser startup failed (probe_start_view)");
        if (stage == "creating")
        {
            // Creation accepted; OnAfterCreated cannot have run before any pump.
            stageRequested = true;
            stageMatched = probe_create_pending() == 1;
            Phase(stageMatched ? "managed-close-request (creating)" : "creating-trigger-rejected");
            window.Close();
        }
        // A pending close reaches native before the first message-loop work.
        probe_pump(closing || stage == "creating" ? 1 : 0);

        if (interactive) Console.WriteLine($"Manual input mode: close the window or wait {closeAfter} s");
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        bool loaded = false;
        // Dialog check: 0 not started, 1 Avalonia open, 2 Chromium open, 3 passed, -1 failed.
        int dialogs = 0;
        bool paneAttached = false, reportedFollowup = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += async (_, _) => {
            if (!reportedFollowup)
            {
                reportedFollowup = true;
                Console.Error.WriteLine("Probe: next Avalonia timer tick");
            }
            if (!paneAttached && header.TranslatePoint(new Point(0, header.Bounds.Height), window) is { } bottom &&
                probe_verify_pane(bottom.Y) == 1) paneAttached = true;
            bool sampleClose = recovery != null && closing && (++closeTicks is 1 or 100 or 500);
            if (sampleClose) TraceClose("pump entry");
            int state = probe_pump(closing || dialogs < 0 || elapsed.Elapsed.TotalSeconds >= closeAfter ? 1 : 0);
            if (sampleClose) TraceClose("pump return");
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
        TraceClose("loop exit");
        GC.KeepAlive(onClose);
        timer.Stop();
        GC.KeepAlive(loadStartHook);
        var counts = StageCounts();
        if (stage is not null)
            Console.Error.WriteLine($"Stage counts: created={counts[0]} beforeClose={counts[1]} closeCalls={counts[2]} " +
                                    $"mainLoadStarts={counts[3]} attachFailures={counts[4]} closePendingCreation={counts[5]}");
        if (!closed)
        {
            // Never call CefShutdown or delete the profile with a live browser.
            Console.Error.WriteLine("Browser did not close; skipping unsafe shutdown");
            if (stage == "timeout")
            {
                Phase(suppressed && counts[1] == 1
                    ? "timeout-simulated (exit 3, profile retained)"
                    : "timeout-unexpected (exit 3, profile retained)");
                // The runner removes only this directory after all test processes exit.
                Console.Error.WriteLine($"Profile retained: {profile.FullName}");
            }
            return 3;
        }
        bool recovered = recovery == null || probe_recovered() == 1;
        probe_shutdown();
        if (window.IsVisible) window.Close();
        profile.Delete(true);
        if (stage is "creating" or "loading")
        {
            profile.Refresh();
            bool cleaned = !profile.Exists;
            Phase(cleaned ? "cleanup-complete" : "cleanup-failed");
            bool verified = stageRequested && stageMatched && !lateTrigger && cleaned &&
                            counts[0] == 1 && counts[1] == 1 && counts[4] == 0 &&
                            (stage != "creating" || counts[5] == 1) &&
                            (stage != "loading" || counts[3] >= 1);
            if (!verified) { Console.Error.WriteLine($"Early close ({stage}) not verified"); return 1; }
            Console.WriteLine($"Early close verified ({stage})");
            return 0;
        }
        if (interactive && dialogs != 3) { Console.Error.WriteLine("Dialog cancellation check did not pass"); return 1; }
        return loaded && recovered ? 0 : 1;
    }
}
