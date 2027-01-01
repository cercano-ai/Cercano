using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Failed updates: fake updater and opener, log root inside the fixture's temporary folder.
public partial class DesktopUpdateTests
{
    private const string Private = "/Users/private-person/secret-folder/";

    private static string LogFile(UpdateHandoffTests.LaunchFixture launch) =>
        Path.Combine(launch.Root, "logs", "Cercano", "Diagnostics", UpdateLog.FileName);

    private static void FakeUpdater(UpdateHandoffTests.LaunchFixture launch, int exit, params string[] stderr) =>
        File.WriteAllText(Path.Combine(launch.Project, "update-desktop.py"),
            $"import sys\nfor line in {JsonSerializer.Serialize(stderr)}: print(line, file=sys.stderr)\nsys.exit({exit})\n");

    private static void UseFakeLaunch(WorkspaceViewModel model, UpdateHandoffTests.LaunchFixture launch, string? logRoot = null)
    {
        model.UpdateLog = new(() => logRoot ?? Path.Combine(launch.Root, "logs"));
        model.StartDesktopUpdate = (chat, token) => UpdateLaunch.StartAsync(launch.Project, launch.Store, chat, false,
            () => model.CanFinishDesktopUpdate, token, model.ReportUpdateStage, Stub(launch), model.CaptureUpdateDrafts);
    }

    [AvaloniaFact]
    public async Task BuildFailureIsLoggedShownAndCopiedWithoutPrivateOutput()
    {
        using var launch = new UpdateHandoffTests.LaunchFixture();
        FakeUpdater(launch, 1, "cercano-update:desktop", "Building in " + Private,
            Private + "Foo.cs(12,3): error CS1002: ; expected near \"sk-secret-token\" [" + Private + "x.csproj]",
            "API_KEY=sk-secret-token curl https://private-person:hunter2@host",
            "update-desktop: desktop build failed (exit 3)");
        using var source = await Open(null);
        var model = source.Model;
        UseFakeLaunch(model, launch);
        model.Draft = "private-draft";
        source.Control<Button>("RebuildButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        for (var i = 0; i < 500 && model.Updating; i++) await Task.Delay(10);

        const string reason = "Build error CS1002 (missing semicolon) at Foo.cs:12.";
        Assert.Equal("Update did not start. Your chat is unchanged.\nFailed step: desktop app build (exit status 3)\n" + reason +
            $"\nLog: {UpdateLog.Location}\nFix the problem, then try again.", source.Control<TextBlock>("RebuildStatus").Text);
        var log = File.ReadAllText(LogFile(launch));
        var entry = JsonDocument.Parse(Assert.Single(File.ReadAllLines(LogFile(launch)))).RootElement;
        Assert.Equal("desktopBuild", entry.GetProperty("step").GetString());
        Assert.Equal(reason, entry.GetProperty("reason").GetString());
        Assert.Equal(3, entry.GetProperty("exitStatus").GetInt32());
        Assert.InRange(entry.GetProperty("utc").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow);
        Assert.Equal(["utc", "step", "reason", "exitStatus"], entry.EnumerateObject().Select(p => p.Name));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(LogFile(launch)));

        var copy = source.Control<Button>("RebuildCopyError");
        Assert.True(copy.IsVisible);
        Assert.True(source.Control<Button>("HelpCopyUpdateError").IsVisible);
        copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        for (var i = 0; i < 100 && !Equals(copy.Content, "Copied"); i++) await Task.Delay(10);
        Assert.Equal("Copied", copy.Content);
        var copied = await source.Window.Clipboard!.TryGetTextAsync();
        Assert.Equal(model.UpdateError, copied);
        Assert.Contains(reason, copied);
        foreach (var text in new[] { log, copied!, model.UpdateStatus, model.Status })
            foreach (var secret in new[] { "private-", "secret", "hunter2", "/Users", launch.Root, "curl", "mine" })
                Assert.DoesNotContain(secret, text);

        // The same window can retry, and success clears the error.
        Assert.Equal("private-draft", model.Draft);
        Assert.True(model.CanRestartWithUpdate);
        model.StartDesktopUpdate = (_, _) => Task.CompletedTask;
        await model.RestartWithUpdate();
        Assert.StartsWith("Update started", model.UpdateStatus);
        Assert.False(copy.IsVisible);
    }

    [AvaloniaTheory]
    [InlineData(1, "Preflight", "Another desktop update is already running.", "update-desktop: another desktop update is already running for /Users/private-x")]
    [InlineData(78, "Agent", "The conversation database needs an upgrade. Run cercano in a terminal first.", "cercano-update:desktop",
        "x.cs(1,1): error CS0103: earlier noise", "cercano-update:agent",
        "[cercano] launch refused: desktop update requires compatible store; no upgrade performed, run ordinary cercano",
        "Desktop update requires existing prepared, compatible state; run ordinary cercano to prepare or upgrade.",
        "update-desktop: agent desktop update failed (exit 78)")]
    [InlineData(2, "Agent", "Compile error at model.go:7.", "cercano-update:agent", "internal/private-x/model.go:7:2: undefined: private-y")]
    [InlineData(1, "Validation", "The launcher returned an invalid agent session.", "cercano-update:validate",
        "update-desktop: launcher selection is not absolute: private-x")]
    [InlineData(9, "DesktopBuild", "The step failed without a recognized error. Run the build in a terminal to see its full output.",
        "cercano-update:desktop", "private-x")]
    public async Task UpdaterFailureKeepsStepReasonAndExit(int exit, string step, string reason, params string[] stderr)
    {
        using var launch = new UpdateHandoffTests.LaunchFixture();
        FakeUpdater(launch, exit == 78 ? 1 : exit, stderr);
        var failure = await Assert.ThrowsAsync<UpdateFailure>(() => UpdateLaunch.StartAsync(launch.Project, launch.Store,
            "mine", false, () => true, CancellationToken.None, _ => { }, Stub(launch)));
        Assert.Equal((step, reason, exit), (failure.Step.ToString(), failure.Reason, failure.ExitCode));
        Assert.DoesNotContain("private-", failure.Details);
        Assert.False(File.Exists(launch.Log));
    }

    [AvaloniaFact]
    public async Task RelaunchFailureAndOwnershipLossAreNamed()
    {
        using var launch = new UpdateHandoffTests.LaunchFixture(exitCode: 5);
        Task Start(Func<bool> current) => UpdateLaunch.StartAsync(launch.Project, launch.Store, "mine", false,
            current, CancellationToken.None, _ => { }, Stub(launch));
        var opener = await Assert.ThrowsAsync<UpdateFailure>(() => Start(() => true));
        Assert.Equal((UpdateStep.Relaunch, 5), (opener.Step, opener.ExitCode!.Value));
        var lost = await Assert.ThrowsAsync<UpdateFailure>(() => Start(() => false));
        Assert.Equal((UpdateStep.Validation, UpdateFailure.ChatChanged), (lost.Step, lost.Reason));

        var owned = true;
        var away = Stub(launch) with { Presence = () => { owned = false; return Task.FromResult(WindowPresence.Away); }, Interval = TimeSpan.FromMilliseconds(1) };
        var waiting = await Assert.ThrowsAsync<UpdateFailure>(() => UpdateLaunch.StartAsync(launch.Project, launch.Store, "mine",
            false, () => owned, CancellationToken.None, _ => { }, away));
        Assert.Equal((UpdateStep.Relaunch, UpdateFailure.ChatChanged), (waiting.Step, waiting.Reason));
    }

    [AvaloniaFact]
    public async Task LoggingAndClipboardFailuresStillAllowRetry()
    {
        using var launch = new UpdateHandoffTests.LaunchFixture();
        FakeUpdater(launch, 1, "cercano-update:desktop", "dotnet: command not found");
        var blocked = Path.Combine(launch.Root, "not-a-folder");
        File.WriteAllText(blocked, "keep");
        using var source = await Open(null);
        UseFakeLaunch(source.Model, launch, blocked);
        await source.Model.RestartWithUpdate();
        Assert.Contains("The .NET SDK was not found.", source.Model.UpdateStatus);
        Assert.Contains("The log could not be saved. Copy the error details instead.", source.Model.UpdateStatus);
        Assert.DoesNotContain(UpdateLog.Location, source.Model.UpdateStatus);
        Assert.Equal("keep", File.ReadAllText(blocked));
        Assert.True(source.Model.CanRestartWithUpdate);
        Assert.False(source.Model.DraftHandoffPending);
        await source.Window.CopyUpdateError(null);
        Assert.Equal("Could not copy. Try again", source.Model.UpdateCopyLabel);
    }

    [AvaloniaFact]
    public async Task ClosingTheAppIsNotLoggedAsAFailure()
    {
        using var launch = new UpdateHandoffTests.LaunchFixture();
        using var lifetime = new CancellationTokenSource();
        using var source = await Open((_, token) => { lifetime.Cancel(); token.ThrowIfCancellationRequested(); return Task.CompletedTask; }, lifetime.Token);
        source.Model.UpdateLog = new(() => Path.Combine(launch.Root, "logs"));
        await source.Model.RestartWithUpdate();
        Assert.False(source.Model.HasUpdateError);
        Assert.False(File.Exists(LogFile(launch)));
    }

    [Fact]
    public async Task LogStaysBoundedKeepsNewestAndRefusesSymlinks()
    {
        using var launch = new UpdateHandoffTests.LaunchFixture();
        var log = new UpdateLog(() => Path.Combine(launch.Root, "logs"), maxBytes: 1000);
        for (var i = 0; i < 40; i++)
        {
            Assert.True(await log.SaveAsync(new(UpdateStep.Agent, "Synthetic.", i)));
            Assert.InRange(new FileInfo(LogFile(launch)).Length, 1, 1000);
        }
        var exits = File.ReadAllLines(LogFile(launch))
            .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("exitStatus").GetInt32()).ToArray();
        Assert.True(exits.Length > 1);
        Assert.Equal(Enumerable.Range(40 - exits.Length, exits.Length), exits);

        var target = Path.Combine(launch.Root, "target");
        File.WriteAllText(target, "keep");
        File.Delete(LogFile(launch));
        File.CreateSymbolicLink(LogFile(launch), target);
        Assert.False(await log.SaveAsync(new(UpdateStep.Agent, "Synthetic.")));
        Assert.Equal("keep", File.ReadAllText(target));
    }
}
