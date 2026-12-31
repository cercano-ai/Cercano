using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

internal class Probe : Application
{
    [DllImport("probe")] static extern void probe_prepare();
    [DllImport("probe")] static extern int probe_start(nint window, string profile, Action closed);
    [DllImport("probe")] static extern int probe_pump(int close);
    [DllImport("probe")] static extern void probe_shutdown();
    [DllImport("probe")] static extern int probe_can_close();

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
        bool closing = false, closed = false;
        window.Closing += (_, e) => { closing = true; e.Cancel = !closed && probe_can_close() == 0; Console.WriteLine($"cancel={e.Cancel}"); };
        window.Closed += (_, _) => Console.WriteLine("Window closed");
        window.Show();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(closeAfter + 12));
        Action onClose = () => { closed = true; timeout.Cancel(); };
        var handle = window.TryGetPlatformHandle();
        if (handle?.HandleDescriptor != "NSWindow" || probe_start(handle.Handle, profile.FullName, onClose) != 1)
            throw new InvalidOperationException($"Browser startup failed ({handle?.HandleDescriptor})");

        if (interactive) Console.WriteLine($"Manual input mode: close the window or wait {closeAfter} s");
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        bool loaded = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => {
            int state = probe_pump(closing || elapsed.Elapsed.TotalSeconds >= closeAfter ? 1 : 0);
            if (state == 1 && !loaded) { loaded = true; Console.WriteLine("Fixture loaded"); }

        };
        timer.Start();
        Dispatcher.UIThread.MainLoop(timeout.Token);
        GC.KeepAlive(onClose);
        timer.Stop();
        if (!closed) throw new TimeoutException("Browser did not close");
        probe_shutdown();
        if (window.IsVisible) window.Close();
        profile.Delete(true);
        return loaded ? 0 : 1;
    }
}
