using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Help > Update same-Space handoff: the updated app is opened only once the source
// window is on the active Space and not minimized, and the source placement is
// passed once to the replacement before it is first shown. The build and opener
// are stubs; nothing real is launched.
public class UpdateHandoffTests
{
    [AvaloniaFact]
    public async Task WaitsWhileAwayAndReportsReturnOnce()
    {
        var states = new Queue<WindowPresence>([WindowPresence.Away, WindowPresence.Away, WindowPresence.Active]);
        var stages = new List<string>();
        var activated = 0;
        var handoff = new UpdateHandoff(() => Task.FromResult(states.Dequeue()), () => { activated++; return Task.CompletedTask; },
            () => Task.FromResult<string?>(null), Interval: TimeSpan.FromMilliseconds(1));
        await handoff.WaitForWindowAsync(() => true, stages.Add, CancellationToken.None);
        Assert.Equal([UpdateHandoff.ReturnStage], stages);
        Assert.Empty(states);
        Assert.Equal(0, activated);
    }

    [AvaloniaFact]
    public async Task UnknownPresenceActivatesWindowAndContinues()
    {
        var stages = new List<string>();
        var activated = 0;
        var handoff = new UpdateHandoff(() => Task.FromResult(WindowPresence.Unknown), () => { activated++; return Task.CompletedTask; },
            () => Task.FromResult<string?>(null));
        await handoff.WaitForWindowAsync(() => true, stages.Add, CancellationToken.None);
        Assert.Equal(1, activated);
        Assert.Empty(stages);
    }

    [AvaloniaFact]
    public async Task WaitHonorsCancellationAndOwnershipLoss()
    {
        using var cancel = new CancellationTokenSource();
        var away = new UpdateHandoff(() => Task.FromResult(WindowPresence.Away), () => Task.CompletedTask,
            () => Task.FromResult<string?>(null), Interval: TimeSpan.FromMilliseconds(1));
        var wait = away.WaitForWindowAsync(() => true, _ => cancel.Cancel(), cancel.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);

        var owned = true;
        var lost = away.WaitForWindowAsync(() => owned, _ => owned = false, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => lost);
    }

    [AvaloniaFact]
    public async Task IntegrationOpensOnlyAfterReturnWithLatestPlacement()
    {
        using var fixture = new LaunchFixture();
        var window = new MainWindow();
        window.LoadWindowSize(Path.Combine(fixture.Root, "window.json")); // stale 800x600 on disk
        window.Show();
        window.Width = 1111;
        window.Height = 777;
        window.UpdateLayout();
        var presence = WindowPresence.Away;
        var stages = new List<string>();
        var real = DesktopApp.HandoffFor(window);
        var handoff = real with
        {
            Presence = async () => { var seen = presence; presence = WindowPresence.Active; await real.Presence(); return seen; },
            Opener = fixture.Opener, Interval = TimeSpan.FromMilliseconds(1)
        };
        await UpdateLaunch.StartAsync(fixture.Project, fixture.Store, "mine", false, () => true, CancellationToken.None,
            message => { stages.Add(message); if (message == UpdateHandoff.ReturnStage) Assert.False(File.Exists(fixture.Log)); }, handoff);

        Assert.Equal(["Building the desktop app…", UpdateHandoff.ReturnStage, "Opening the updated app…"], stages);
        var args = File.ReadAllLines(fixture.Log);
        var placement = WindowPlacement.Parse(args.Single(a => a.StartsWith(WindowPlacement.Key + "=")).Split('=', 2)[1]);
        Assert.Equal(window.ClientSize.Width, placement!.Width);
        Assert.Equal(window.ClientSize.Height, placement.Height);
        Assert.Equal(window.Position, placement.Position);
        Assert.Contains(args, a => a.StartsWith("CERCANO_DESKTOP_RESTART=" + Environment.ProcessId + ":mine"));
        window.Close();
    }

    [AvaloniaFact]
    public async Task IntegrationNeverOpensAfterOwnershipLossOrCancellation()
    {
        using var fixture = new LaunchFixture();
        var owned = true;
        var handoff = new UpdateHandoff(() => Task.FromResult(WindowPresence.Away), () => Task.CompletedTask,
            () => Task.FromResult<string?>("1,2,3,4"), fixture.Opener, TimeSpan.FromMilliseconds(1));
        await Assert.ThrowsAnyAsync<Exception>(() => UpdateLaunch.StartAsync(fixture.Project, fixture.Store, "mine", false,
            () => owned, CancellationToken.None, _ => owned = false, handoff));
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UpdateLaunch.StartAsync(fixture.Project, fixture.Store,
            "mine", false, () => true, cancel.Token, message => { if (message == UpdateHandoff.ReturnStage) cancel.Cancel(); }, handoff));
        Assert.False(File.Exists(fixture.Log));
    }

    [AvaloniaFact]
    public async Task InvalidPlacementIsNotForwarded()
    {
        using var fixture = new LaunchFixture();
        var handoff = new UpdateHandoff(() => Task.FromResult(WindowPresence.Active), () => Task.CompletedTask,
            () => Task.FromResult<string?>("NaN,600"), fixture.Opener);
        await UpdateLaunch.StartAsync(fixture.Project, fixture.Store, "mine", false, () => true, CancellationToken.None, _ => { }, handoff);
        Assert.DoesNotContain(File.ReadAllLines(fixture.Log), a => a.StartsWith(WindowPlacement.Key));
    }

    [AvaloniaFact]
    public async Task RelaunchPassesBuiltCheckoutNotInheritedRepo()
    {
        using var fixture = new LaunchFixture();
        using var env = new Env(("CERCANO_REPO", "/inherited/main"));
        var handoff = new UpdateHandoff(() => Task.FromResult(WindowPresence.Active), () => Task.CompletedTask,
            () => Task.FromResult<string?>(null), fixture.Opener);
        await UpdateLaunch.StartAsync(fixture.Project, fixture.Store, "mine", false, () => true, CancellationToken.None, _ => { }, handoff);
        var args = File.ReadAllLines(fixture.Log);
        var repo = args.Where(a => a.StartsWith("CERCANO_REPO=")).ToArray();
        Assert.Equal(["CERCANO_REPO=" + Path.GetFullPath(fixture.Root)], repo);
        Assert.Equal("--env", args[Array.IndexOf(args, repo[0]) - 1]);
        Assert.Equal(["--dev-host", fixture.Selection], args.SkipWhile(a => a != "--args").Skip(1));
    }

    [Theory]
    [InlineData("10,-20,900.5,700", 10, -20, 900.5, 700)]
    [InlineData("900,700", null, null, 900.0, 700)]
    public void ParsesValidPlacement(string value, int? x, int? y, double width, double height)
    {
        var placement = WindowPlacement.Parse(value)!;
        Assert.Equal(x is { } px ? new PixelPoint(px, y!.Value) : null, placement.Position);
        Assert.Equal((width, height), (placement.Width, placement.Height));
        Assert.Equal(placement, WindowPlacement.Parse(placement.Format()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1,2,3")]
    [InlineData("0,600")]
    [InlineData("-5,600")]
    [InlineData("Infinity,600")]
    [InlineData("1e400,600")]
    [InlineData("200000,600")]
    [InlineData("1,2,800,600,9")]
    [InlineData("x,2,800,600")]
    [InlineData("2000000,0,800,600")]
    [InlineData("1.5,2,800,600")]
    public void RejectsInvalidPlacement(string value) => Assert.Null(WindowPlacement.Parse(value));

    [AvaloniaFact]
    public void ReplacementAppliesOneShotPlacementBeforeShow()
    {
        using var env = new Env(("CERCANO_DESKTOP_RESTART", "1:mine"), (WindowPlacement.Key, "0,0,901,702"));
        var window = new MainWindow();
        Assert.True(window.ApplyUpdatePlacement());
        Assert.Null(Environment.GetEnvironmentVariable(WindowPlacement.Key)); // consumed
        Assert.Equal((901d, 702d), (window.Width, window.Height));
        Assert.False(window.ApplyUpdatePlacement()); // one shot
        window.Show();
        Assert.Equal(new Size(901, 702), window.ClientSize);
        window.Close();
    }

    [AvaloniaFact]
    public void ReplacementIgnoresPositionWithoutScreen()
    {
        using var env = new Env(("CERCANO_DESKTOP_RESTART", "1:mine"), (WindowPlacement.Key, "-900000,-900000,1300,700"));
        var window = new MainWindow();
        var location = window.WindowStartupLocation;
        Assert.True(window.ApplyUpdatePlacement());
        Assert.Equal(location, window.WindowStartupLocation); // off every screen: default placement
        Assert.Equal((1300d, 700d), (window.Width, window.Height));
    }

    [AvaloniaFact]
    public void NormalLaunchIgnoresAndClearsPlacement()
    {
        using var env = new Env(("CERCANO_DESKTOP_RESTART", null), (WindowPlacement.Key, "0,0,901,702"));
        var window = new MainWindow();
        var (width, height) = (window.Width, window.Height);
        Assert.False(window.ApplyUpdatePlacement());
        Assert.Null(Environment.GetEnvironmentVariable(WindowPlacement.Key));
        Assert.Equal((width, height), (window.Width, window.Height));

        using var invalid = new Env(("CERCANO_DESKTOP_RESTART", "1:mine"), (WindowPlacement.Key, "1,2,NaN,5"));
        Assert.False(window.ApplyUpdatePlacement());
        Assert.Equal((width, height), (window.Width, window.Height));
        Assert.False(new MainWindow().ApplyUpdatePlacement()); // no variable at all
    }

    [AvaloniaFact]
    public void MinimizedHeadlessWindowIsAwayAndOmitsPosition()
    {
        var window = new MainWindow();
        window.Show();
        Assert.NotEqual(WindowPresence.Away, MacWindowSpace.Presence(window));
        window.WindowState = WindowState.Minimized;
        Assert.Equal(WindowPresence.Away, MacWindowSpace.Presence(window));
        Assert.Null(window.CurrentPlacement()?.Position);
        window.Close();
    }

    private sealed class Env : IDisposable
    {
        private readonly (string, string?)[] saved;
        public Env(params (string Name, string? Value)[] values)
        {
            saved = values.Select(v => (v.Name, Environment.GetEnvironmentVariable(v.Name))).ToArray();
            foreach (var (name, value) in values) Environment.SetEnvironmentVariable(name, value);
        }
        public void Dispose() { foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value); }
    }

    internal sealed class LaunchFixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("cercano-handoff-").FullName;
        public string Project => Path.Combine(Root, "source", "clients", "desktop");
        public string Store => Path.Combine(Root, "state", "conversations.db");
        public string Opener => Path.Combine(Root, "open-stub");
        public string Log => Path.Combine(Root, "open.log");
        public string EnvironmentLog => Path.Combine(Root, "env.log");
        public string Selection => Path.Combine(Root, "state", "selections", "s.json");

        public LaunchFixture(int exitCode = 0, string conversation = "mine")
        {
            var state = Path.Combine(Root, "state");
            Directory.CreateDirectory(Project);
            Directory.CreateDirectory(Path.Combine(state, "selections"));
            var token = Path.Combine(state, "token");
            File.WriteAllText(token, new string('a', 64));
            File.SetUnixFileMode(token, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var selection = Selection;
            File.WriteAllText(selection, JsonSerializer.Serialize(new
            {
                endpoint = "127.0.0.1:9", tokenFile = token, conversation, epoch = "1",
                identity = new { host = "h", build = "b", contract = "c", schema = 1, store = Store }
            }));
            File.WriteAllText(Path.Combine(Project, "update-desktop.py"),
                $"import sys\nprint('cercano-update:desktop', file=sys.stderr)\nprint({JsonSerializer.Serialize(selection)})\n");
            File.WriteAllText(Opener, $"#!/bin/sh\nfor a in \"$@\"; do printf '%s\\n' \"$a\"; done > '{Log}'\n/usr/bin/env | /usr/bin/grep -o 'private-' > '{EnvironmentLog}'\nexit {exitCode}\n");
            File.SetUnixFileMode(Opener, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void Dispose() => Directory.Delete(Root, true);
    }
}
