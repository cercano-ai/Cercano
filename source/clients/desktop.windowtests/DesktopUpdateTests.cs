using Avalonia.Automation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Restart with Update in the Help overlay: shown only when the host provides the
// callback, never started without an explicit click, refused while the pinned
// chat is busy, with a private handoff for unsent state.
public partial class DesktopUpdateTests
{
    private const string RestartKey = "CERCANO_DESKTOP_RESTART";
    private const string UnexpectedFailure = "Update did not start. Your chat is unchanged.\nFailed step: preflight checks\n" +
        "Unexpected error (InvalidOperationException).\nFix the problem, then try again.";

    [AvaloniaFact]
    public async Task HiddenWithoutCallbackAndNeverStartedOnLoad()
    {
        var calls = 0;
        using var plain = await Open(callback: null);
        Assert.False(plain.Model.ShowRestartWithUpdate);
        Assert.False(plain.Control<StackPanel>("HelpUpdate").IsVisible);

        using var fixture = await Open((_, _) => { calls++; return Task.CompletedTask; });
        Assert.True(fixture.Model.ShowRestartWithUpdate);
        var button = fixture.Control<Button>("HelpRestartWithUpdate");
        Assert.Equal("Restart with Update", AutomationProperties.GetName(button));
        Assert.Equal(0, calls); // no startup auto-build
    }

    [AvaloniaFact]
    public async Task SuccessPassesPinnedChatAndLifetime()
    {
        using var lifetime = new CancellationTokenSource();
        (string Chat, CancellationToken Token)? seen = null;
        var gate = new TaskCompletionSource();
        using var fixture = await Open(async (chat, token) => { seen = (chat, token); await gate.Task; }, lifetime.Token);
        fixture.Control<Button>("HelpButton").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var run = fixture.Model.RestartWithUpdate();
        Assert.True(fixture.Model.ChangingChat);
        Assert.False(fixture.Model.CanRestartWithUpdate);
        Assert.Contains("Building the update", fixture.Model.UpdateStatus);
        await fixture.Model.RestartWithUpdate(); // double click is ignored
        var bar = fixture.Control<ProgressBar>("UpdateProgress");
        Assert.True(bar.IsEffectivelyVisible && bar.IsIndeterminate);
        var stages = new List<string>();
        await UpdateLaunch.ReadProgressAsync(new StringReader(
            "cercano-update:desktop\nprivate-output\ncercano-update:agent\ncercano-update:validate\n"), message =>
        {
            fixture.Model.ReportUpdateStage(message);
            stages.Add(fixture.Control<TextBlock>("HelpUpdateStatus").Text!);
        }, lifetime.Token);
        Assert.Equal(new[] { "Building the desktop app…", "Building and starting the agent…", "Checking the new agent session…" }, stages);
        gate.SetResult();
        await run;
        Assert.False(bar.IsVisible);
        Assert.Equal("mine", seen!.Value.Chat);
        Assert.Equal(lifetime.Token, seen.Value.Token);
        Assert.False(fixture.Model.ChangingChat);
        Assert.Contains("Update started", fixture.Model.UpdateStatus);
    }

    [AvaloniaFact]
    public async Task DoubleClickStartsOnce()
    {
        var calls = 0;
        var gate = new TaskCompletionSource();
        using var fixture = await Open(async (_, _) => { calls++; await gate.Task; });
        var first = fixture.Model.RestartWithUpdate();
        var second = fixture.Model.RestartWithUpdate();
        gate.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(1, calls);
    }

    [AvaloniaFact]
    public async Task FailureShowsFixedTextAndRestoresChat()
    {
        using var fixture = await Open((_, _) => throw new InvalidOperationException("/secret/path build log"));
        await fixture.Model.RestartWithUpdate();
        Assert.False(fixture.Model.ChangingChat);
        Assert.True(fixture.Model.CanRestartWithUpdate);
        Assert.Equal(UnexpectedFailure, fixture.Model.UpdateStatus);
        Assert.DoesNotContain("secret", fixture.Model.Status);
        fixture.Window.UpdateLayout();
        var status = fixture.Control<TextBlock>("HelpUpdateStatus");
        Assert.True(status.IsVisible);
        Assert.Equal(fixture.Model.UpdateStatus, status.Text);
    }

    [AvaloniaFact]
    public async Task RebuildStartsWithDraftInAnotherChat()
    {
        var calls = 0;
        using var fixture = await Open((_, _) => { calls++; return Task.CompletedTask; });
        fixture.Model.Selected = fixture.Model.Chats.First(c => c.Id == "other");
        await fixture.Model.HistoryLoaded;
        fixture.Model.Draft = "unsent";
        fixture.Model.NewChat(); // back to the pinned chat
        await fixture.Model.HistoryLoaded;
        Assert.Equal("mine", fixture.Model.Selected?.Id);
        await fixture.Model.RestartWithUpdate();
        Assert.Equal("unsent", DraftOf(fixture.Model, "other"));
        Assert.True(calls == 1, $"Fake launcher calls: {calls}; update status: {fixture.Model.UpdateStatus}");
    }

    [AvaloniaFact]
    public async Task FakeLaunchRestoresViewedChatAndHoldsQueuedPrompts()
    {
        using var launch = new UpdateHandoffTests.LaunchFixture(conversation: "temporary");
        using var source = await Open(null);
        var model = source.Model;
        model.Draft = "in-flight";
        var turn = model.Submit();
        Assert.Equal(["in-flight"], source.Session.Sends);
        model.Draft = "private-queue-first";
        await model.Submit();
        var queuedDraft = "private-queue-last " + model.RegisterImages([new("", "image/png", [9, 8])]);
        model.Draft = queuedDraft;
        await model.Submit();
        source.Session.Reply.SetException(new IOException()); // leave staged prompts unsent
        await turn;
        Assert.True(model.CanCheckHistory);
        await model.CheckHistory();
        Assert.Equal(["in-flight"], source.Session.Sends);
        Assert.Equal(["private-queue-first", queuedDraft], model.QueuedPrompts);
        model.Draft = "private-owner";
        model.Selected = model.Chats.Single(c => c.Id == "other");
        await model.HistoryLoaded;
        var marker = model.RegisterImages([new("", "image/png", [1, 2, 3])]);
        model.Draft = "private-other " + marker;
        bool editedDuringBuild = false;
        model.StartDesktopUpdate = (chat, token) => UpdateLaunch.StartAsync(launch.Project, launch.Store, chat, false,
            () => model.CanFinishDesktopUpdate, token, stage =>
            {
                model.ReportUpdateStage(stage);
                if (stage != "Building the desktop app…") return;
                model.Draft = "private-late-edit " + marker;
                editedDuringBuild = true;
            }, Stub(launch), model.CaptureUpdateDrafts, model.Selected?.Id);
        await model.RestartWithUpdate();
        Assert.True(editedDuringBuild);
        Assert.True(model.DraftHandoffPending);
        Assert.False(model.CanSubmit);
        Assert.False(model.CanRestartWithUpdate);
        Assert.StartsWith("Update started", model.UpdateStatus);
        var openerArgs = File.ReadAllText(launch.Log);
        Assert.Contains(launch.Selection, openerArgs);
        Assert.Equal($"{RestartKey}={Environment.ProcessId}:mine",
            Assert.Single(File.ReadAllLines(launch.Log), arg => arg.StartsWith(RestartKey + "=")));
        Assert.DoesNotContain("private-", openerArgs);
        Assert.DoesNotContain("private-", File.ReadAllText(launch.EnvironmentLog));
        Assert.DoesNotContain("private-", model.UpdateStatus);

        var target = PinnedHost.Load(launch.Selection, installed: true).DesktopDraftTarget;
        using var replacement = await Open(null, session: new PinnedFixture { PinnedConversation = "temporary" });
        using var owner = new PinnedFixture();
        var resumed = TrackResume(replacement.Model, owner);
        var restored = replacement.Model;
        var handoffPath = launch.Selection + ".drafts";
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(handoffPath));
        foreach (var wrong in new[] { target with { Host = "different" }, target with { Epoch = "different" },
            target with { Store = "/other-store" }, target with { Conversation = "different" } })
            Assert.Throws<InvalidDataException>(() => UpdateDraftHandoff.Restore(launch.Selection, wrong, "mine", restored.ImportUpdateDrafts));
        Assert.Throws<InvalidDataException>(() => UpdateDraftHandoff.Restore(launch.Selection, target, "other", restored.ImportUpdateDrafts));
        var temporary = restored.Selected;
        restored.Selected = restored.Chats.Single(chat => chat.Id == "other");
        await restored.HistoryLoaded;
        restored.Draft = "typed on replacement";
        Assert.Throws<InvalidDataException>(() => UpdateDraftHandoff.Restore(launch.Selection, target, "mine", restored.ImportUpdateDrafts));
        Assert.Equal("typed on replacement", restored.Draft);
        Assert.True(File.Exists(handoffPath));
        restored.Draft = "";
        restored.Selected = temporary;
        var handoff = UpdateDraftHandoff.Restore(launch.Selection, target, "mine", restored.ImportUpdateDrafts);
        Assert.Equal(new UpdateChatSelection("mine", "other"), handoff);
        await restored.RestoreUpdatedWorkspaceAsync(handoff!.Owner, handoff.Viewed);
        Assert.Null(UpdateDraftHandoff.Restore(launch.Selection, target, "mine", _ => throw new InvalidOperationException()));
        Assert.Equal(["mine"], resumed);
        Assert.Equal("other", restored.Selected?.Id);
        Assert.False(restored.CanSend);
        Assert.True(restored.CanSubmit); // Only a new submit may resume the viewed chat.
        Assert.Equal("private-late-edit " + marker, restored.Draft);
        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.Single(restored.Thumbnails).Block.Data);
        Assert.Empty(restored.QueuedPrompts);
        Assert.Empty(replacement.Session.Sends);
        Assert.Empty(owner.Sends);
        restored.NewChat();
        await restored.HistoryLoaded;
        Assert.Equal("private-owner", restored.Draft);
        Assert.Equal(["private-queue-first", queuedDraft], restored.QueuedPrompts);
        Assert.Empty(owner.Sends);
        owner.Reply.SetResult();
        await restored.Submit(); // sending the edited draft must not release the queue
        Assert.Equal(["private-owner"], owner.Sends);
        Assert.Equal(2, restored.QueuedPrompts.Count);
        await restored.Submit(); // an explicit empty submit releases only the next held prompt
        Assert.Equal(["private-owner", "private-queue-first"], owner.Sends);
        Assert.True(restored.TryUnstageLast());
        Assert.Equal(queuedDraft, restored.Draft);
        Assert.Equal(new byte[] { 9, 8 }, Assert.Single(restored.Thumbnails).Block.Data);
        Assert.Empty(restored.QueuedPrompts);
    }

    [AvaloniaTheory]
    [InlineData("other", true, "other")]
    [InlineData("other", false, "mine")]
    [InlineData(null, true, "mine")]
    [InlineData("mine", true, "mine")]
    public async Task FakeLaunchWithNoDraftsRestoresOnlySavedSelection(string? viewed, bool saved, string expected)
    {
        using var launch = new UpdateHandoffTests.LaunchFixture(conversation: "temporary");
        using var source = await Open(null);
        var model = source.Model;
        model.Selected = model.Chats.SingleOrDefault(chat => chat.Id == viewed);
        await model.HistoryLoaded;
        model.StartDesktopUpdate = (chat, token) => UpdateLaunch.StartAsync(launch.Project, launch.Store, chat, false,
            () => source.Session.PinnedConversation == chat && model.CanFinishDesktopUpdate,
            token, model.ReportUpdateStage, Stub(launch), model.CaptureUpdateDrafts, model.Selected?.Id);
        await model.RestartWithUpdate();
        Assert.StartsWith("Update started", model.UpdateStatus);
        Assert.Equal(viewed, model.Selected?.Id);
        var restart = Assert.Single(File.ReadAllLines(launch.Log), arg => arg.StartsWith(RestartKey + "="));
        Assert.Equal($"{RestartKey}={Environment.ProcessId}:mine", restart);
        var restartOwner = restart.Split(':', 2)[1];

        using var replacement = await Open(null, session: new PinnedFixture { PinnedConversation = "temporary", IncludeOther = saved });
        using var owner = new PinnedFixture();
        var restored = replacement.Model;
        var resumed = TrackResume(restored, owner);
        var target = PinnedHost.Load(launch.Selection, installed: true).DesktopDraftTarget;
        var handoff = UpdateDraftHandoff.Restore(launch.Selection, target, restartOwner, drafts =>
        {
            Assert.Empty(drafts);
            return restored.ImportUpdateDrafts(drafts);
        });
        Assert.Equal(viewed == "other" ? new UpdateChatSelection("mine", "other") : null, handoff);
        await restored.RestoreUpdatedWorkspaceAsync(restartOwner, handoff?.Viewed);
        Assert.False(File.Exists(launch.Selection + ".drafts"));
        Assert.Equal(["mine"], resumed);
        Assert.Equal(expected, restored.Selected?.Id);
        Assert.Equal(saved, restored.Chats.Any(chat => chat.Id == "other"));
        Assert.Empty(restored.Draft);
        Assert.Empty(owner.Sends);
        Assert.Empty(replacement.Session.Sends);
        Assert.Empty(source.Session.Sends);
    }

    private static List<string> TrackResume(WorkspaceViewModel model, PinnedFixture owner)
    {
        var resumed = new List<string>();
        model.AcquireChat = _ => throw new InvalidOperationException("Restart must not acquire a fresh chat.");
        model.AdoptChat = adopted => Assert.Same(owner, adopted);
        model.ResumeOwner = (id, _) =>
        {
            resumed.Add(id);
            Assert.Equal(owner.PinnedConversation, id);
            Assert.Equal(id, model.Selected?.Id); // the production resume callback requires this
            return Task.FromResult<IAgentSession>(owner);
        };
        return resumed;
    }

    [AvaloniaFact]
    public async Task FailedFakeOpenerRetainsDraftsAndUnlocksEditing()
    {
        using var launch = new UpdateHandoffTests.LaunchFixture(exitCode: 1);
        using var source = await Open(null);
        var model = source.Model;
        var marker = model.RegisterImages([new("", "image/png", [1])]);
        model.Draft = "private-failed " + marker;
        model.StartDesktopUpdate = (chat, token) => UpdateLaunch.StartAsync(launch.Project, launch.Store, chat, false,
            () => model.CanFinishDesktopUpdate, token, model.ReportUpdateStage, Stub(launch), model.CaptureUpdateDrafts);
        await model.RestartWithUpdate();
        Assert.True(File.Exists(launch.Log));
        Assert.False(model.DraftHandoffPending);
        Assert.StartsWith("Update did not start", model.UpdateStatus);
        Assert.Equal("private-failed " + marker, model.Draft);
        Assert.Single(model.Thumbnails);
        Assert.Equal([launch.Selection], Directory.GetFiles(Path.GetDirectoryName(launch.Selection)!));
        model.Draft = "still editable";
        Assert.Equal("still editable", model.Draft);
        Assert.Empty(source.Session.Sends);
    }

    private static UpdateHandoff Stub(UpdateHandoffTests.LaunchFixture launch) => new(
        () => Task.FromResult(WindowPresence.Active), () => Task.CompletedTask, () => Task.FromResult<string?>(null), launch.Opener);

    [AvaloniaTheory]
    [InlineData("other")]
    [InlineData(null)]
    public async Task RestartsPinnedOwnerRegardlessOfSelection(string? selected)
    {
        var calls = new List<string>();
        using var fixture = await Open((id, _) => { calls.Add(id); return Task.CompletedTask; });
        fixture.Model.Selected = fixture.Model.Chats.SingleOrDefault(c => c.Id == selected);
        await fixture.Model.HistoryLoaded;
        await fixture.Model.RestartWithUpdate();
        Assert.True(calls.SequenceEqual(["mine"]), $"Launcher calls: {calls.Count}; status: {fixture.Model.UpdateStatus}");
        Assert.Equal(selected, fixture.Model.Selected?.Id);
        Assert.Empty(fixture.Session.Sends);
    }

    [AvaloniaFact]
    public async Task RefusesDuringActiveTurn()
    {
        var calls = 0;
        using var fixture = await Open((_, _) => { calls++; return Task.CompletedTask; });
        fixture.Model.Draft = "hello";
        var send = fixture.Model.Send();
        Assert.True(fixture.Model.CanStop);
        await fixture.Model.RestartWithUpdate();
        Assert.Equal(0, calls);
        Assert.Contains("current reply", fixture.Model.UpdateStatus);
        fixture.Session.Reply.SetResult();
        await send;
    }

    [AvaloniaFact]
    public async Task RefusesWhileHistoryIsLoading()
    {
        var calls = 0;
        var session = new PinnedFixture { HoldHistory = true };
        using var fixture = await Open((_, _) => { calls++; return Task.CompletedTask; }, session: session, awaitHistory: false);
        await fixture.Model.RestartWithUpdate();
        Assert.Equal(0, calls);
        Assert.Contains("finish loading", fixture.Model.UpdateStatus);
        session.History.SetResult();
        await fixture.Model.HistoryLoaded;
    }

    [AvaloniaFact]
    public async Task RefusesWithoutHydratedSession()
    {
        var calls = 0;
        var model = new WorkspaceViewModel { StartDesktopUpdate = (_, _) => { calls++; return Task.CompletedTask; } };
        await model.RestartWithUpdate();
        Assert.Equal(0, calls);
        Assert.Contains("Connect to your chat", model.UpdateStatus);
    }

    [AvaloniaFact]
    public async Task RebuildIconHiddenWithoutDevCallbackAndTakesNoSpace()
    {
        using var plain = await Open(callback: null);
        var host = plain.Control<Panel>("RebuildHost");
        Assert.False(host.IsVisible);
        var help = plain.Control<Button>("HelpButton");
        var preview = plain.Control<ToggleButton>("PreviewToggle");
        Assert.True(help.IsVisible);
        Assert.Equal("Help", AutomationProperties.GetName(help));
        // Gap Help→Preview equals the StackPanel spacing alone: no reserved slot.
        var helpRight = help.TranslatePoint(new Avalonia.Point(help.Bounds.Width, 0), plain.Window)!.Value.X;
        var previewLeft = preview.TranslatePoint(new Avalonia.Point(0, 0), plain.Window)!.Value.X;
        Assert.Equal(14, previewLeft - helpRight, 1);
    }

    [AvaloniaFact]
    public async Task RebuildIconSitsRightOfHelpWithAccessibleName()
    {
        using var fixture = await Open((_, _) => Task.CompletedTask);
        var help = fixture.Control<Button>("HelpButton");
        var button = fixture.Control<Button>("RebuildButton");
        Assert.True(button.IsEffectivelyVisible);
        Assert.Equal("Rebuild and restart", AutomationProperties.GetName(button));
        Assert.Equal("Rebuild and restart", ToolTip.GetTip(button));
        Assert.Equal(Avalonia.Media.Brushes.Transparent, button.Background);
        var bar = Assert.IsType<StackPanel>(fixture.Control<Panel>("RebuildHost").Parent);
        Assert.Equal(bar.Children.IndexOf(help) + 1, bar.Children.IndexOf(fixture.Control<Panel>("RebuildHost")));
        var helpRight = help.TranslatePoint(new Avalonia.Point(help.Bounds.Width, 0), fixture.Window)!.Value.X;
        var iconLeft = button.TranslatePoint(new Avalonia.Point(0, 0), fixture.Window)!.Value.X;
        Assert.InRange(iconLeft - helpRight, 0, 4); // immediately right of Help
        Assert.False(fixture.Control<Panel>("HelpOverlay").IsVisible);
    }

    [AvaloniaFact]
    public async Task RebuildIconClickRunsUpdateOnceWithLiveStatusPopover()
    {
        var calls = 0;
        var gate = new TaskCompletionSource();
        using var fixture = await Open(async (_, _) => { calls++; await gate.Task; });
        var button = fixture.Control<Button>("RebuildButton");
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); // duplicate ignored
        Assert.True(fixture.Control<Avalonia.Controls.Primitives.Popup>("RebuildPopover").IsOpen);
        Assert.True(fixture.Model.Updating);
        var draft = Assert.IsAssignableFrom<TextBox>(fixture.Control<ChatEditor>("Composer").Child);
        Assert.False(draft.IsEffectivelyEnabled);
        var status = fixture.Control<TextBlock>("RebuildStatus");
        Assert.Contains("Building the update", status.Text);
        fixture.Model.ReportUpdateStage("Building the desktop app…");
        Assert.Equal("Building the desktop app…", status.Text);
        Assert.True(fixture.Control<ProgressBar>("RebuildProgress").IsVisible);
        gate.SetResult();
        await Task.Yield();
        for (var i = 0; i < 20 && fixture.Model.Updating; i++) await Task.Delay(10);
        Assert.Equal(1, calls);
        Assert.Contains("Update started", status.Text);
        Assert.False(fixture.Control<Panel>("HelpOverlay").IsVisible);
    }

    [AvaloniaFact]
    public async Task RebuildIconFailureAndRefusalShowInPopover()
    {
        using var failing = await Open((_, _) => throw new InvalidOperationException("/secret/path build log"));
        failing.Control<Button>("RebuildButton").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        for (var i = 0; i < 20 && failing.Model.Updating; i++) await Task.Delay(10);
        var status = failing.Control<TextBlock>("RebuildStatus").Text!;
        Assert.Equal(UnexpectedFailure, status);
        Assert.DoesNotContain("secret", status);
        Assert.True(failing.Model.CanRestartWithUpdate);

        var calls = 0;
        using var busy = await Open((_, _) => { calls++; return Task.CompletedTask; });
        busy.Model.Draft = "active turn";
        var turn = busy.Model.Submit();
        busy.Control<Button>("RebuildButton").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(0, calls);
        Assert.True(busy.Control<Avalonia.Controls.Primitives.Popup>("RebuildPopover").IsOpen);
        Assert.Contains("current reply", busy.Control<TextBlock>("RebuildStatus").Text);
        busy.Session.Reply.SetResult();
        await turn;
    }

    private static string DraftOf(WorkspaceViewModel model, string id)
    {
        var keep = model.Selected;
        model.Selected = model.Chats.First(c => c.Id == id);
        var draft = model.Draft;
        model.Selected = keep;
        return draft;
    }

    private static async Task<UpdateWindow> Open(Func<string, CancellationToken, Task>? callback,
        CancellationToken lifetime = default, PinnedFixture? session = null, bool awaitHistory = true)
    {
        session ??= new PinnedFixture();
        var model = new WorkspaceViewModel { StartDesktopUpdate = callback };
        await model.LoadAsync(session, "test", lifetime);
        if (awaitHistory) await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        window.UpdateLayout();
        return new UpdateWindow(session, model, window);
    }

    private sealed class UpdateWindow(PinnedFixture session, WorkspaceViewModel model, MainWindow window) : IDisposable
    {
        public PinnedFixture Session => session;
        public WorkspaceViewModel Model => model;
        public MainWindow Window => window;
        public T Control<T>(string name) where T : Control => window.FindControl<T>(name)!;
        public void Dispose() { window.Close(); session.Dispose(); }
    }

    private sealed class PinnedFixture : IAgentSession, IImageTurnSession
    {
        public bool HoldHistory { get; init; }
        public TaskCompletionSource History { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string PinnedConversation { get; init; } = "mine";
        public bool IncludeOther { get; init; } = true;
        public List<string> Sends { get; } = [];

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(IncludeOther
                ? [new("mine", "Own", "", ""), new("other", "Other", "", "")]
                : [new("mine", "Own", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            if (HoldHistory && id == "mine") await History.Task.WaitAsync(token);
            yield break;
        }

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            Sends.Add(text);
            await Reply.Task.WaitAsync(token);
            yield return new() { FinalResponse = new() { Output = "Fake reply" } };
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, CancellationToken token) => SendAsync(id, text, token);

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }
}
