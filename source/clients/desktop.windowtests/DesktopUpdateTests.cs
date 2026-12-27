using Avalonia.Automation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Restart with Update in the Help overlay: shown only when the host provides the
// callback, never started without an explicit click, refused while the pinned
// chat is busy or has drafts, and failure text is fixed.
public class DesktopUpdateTests
{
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
        Assert.Equal("Update did not start. Your chat is unchanged. Check the build, then try again.", fixture.Model.UpdateStatus);
        Assert.DoesNotContain("secret", fixture.Model.Status);
        fixture.Window.UpdateLayout();
        var status = fixture.Control<TextBlock>("HelpUpdateStatus");
        Assert.True(status.IsVisible);
        Assert.Equal(fixture.Model.UpdateStatus, status.Text);
    }

    [AvaloniaFact]
    public async Task RefusesDraftInAnotherChat()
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
        Assert.Equal(0, calls);
        Assert.Contains("unsent drafts", fixture.Model.UpdateStatus);
        Assert.Equal("unsent", DraftOf(fixture.Model, "other")); // the draft is kept
    }

    [AvaloniaFact]
    public async Task RefusesWhenPinnedChatIsNotSelected()
    {
        var calls = 0;
        using var fixture = await Open((_, _) => { calls++; return Task.CompletedTask; });
        fixture.Model.Selected = fixture.Model.Chats.First(c => c.Id == "other");
        await fixture.Model.HistoryLoaded;
        await fixture.Model.RestartWithUpdate();
        Assert.Equal(0, calls);
        Assert.Contains("own chat selected", fixture.Model.UpdateStatus);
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
        Assert.Equal("Update did not start. Your chat is unchanged. Check the build, then try again.", status);
        Assert.DoesNotContain("secret", status);
        Assert.True(failing.Model.CanRestartWithUpdate);

        var calls = 0;
        using var busy = await Open((_, _) => { calls++; return Task.CompletedTask; });
        busy.Model.Selected = busy.Model.Chats.First(c => c.Id == "other");
        await busy.Model.HistoryLoaded;
        busy.Control<Button>("RebuildButton").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(0, calls);
        Assert.True(busy.Control<Avalonia.Controls.Primitives.Popup>("RebuildPopover").IsOpen);
        Assert.Contains("own chat selected", busy.Control<TextBlock>("RebuildStatus").Text);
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

    private sealed class PinnedFixture : IAgentSession, ITurnSession
    {
        public bool HoldHistory { get; init; }
        public TaskCompletionSource History { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? PinnedConversation => "mine";

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("mine", "Own", "", ""), new("other", "Other", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            if (HoldHistory && id == "mine") await History.Task.WaitAsync(token);
            yield break;
        }

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await Reply.Task.WaitAsync(token);
            yield break;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }
}
