using System.Runtime.CompilerServices;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Grpc.Core;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class ContextMaintenanceTests
{
    [AvaloniaFact]
    public async Task StateLineShowsTheCountsAndNeverTheSummary()
    {
        using var session = new Fixture();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            model.Draft = "/c";
            await model.Send();
            window.UpdateLayout();
            var page = window.GetVisualDescendants().OfType<UsageSettings>().Single();
            var maintenance = page.GetVisualDescendants().OfType<ContextMaintenance>().Single();
            await Wait(() => StateText(maintenance) is { Length: > 0 });
            Assert.Contains("3 turns", StateText(maintenance));
            Assert.Contains("2 segments", StateText(maintenance));
            Assert.Contains("live: 7 turns", StateText(maintenance));
            Assert.Contains("saved 1200 tokens, sent 800", StateText(maintenance));
            var texts = window.GetVisualDescendants().OfType<TextBlock>().Select(b => b.Text ?? "");
            Assert.DoesNotContain(texts, text => text.Contains("secret-summary"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("Rebuild context", ContextCommand.Rebuild)]
    [InlineData("Compact now", ContextCommand.Compact)]
    [InlineData("Clear compacted context", ContextCommand.Clear)]
    [InlineData("Elide tool results", ContextCommand.Elide)]
    public async Task EachButtonCallsExactlyItsOwnMethod(string label, ContextCommand command)
    {
        using var session = new Fixture();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            model.Draft = "/c";
            await model.Send();
            window.UpdateLayout();
            var maintenance = window.GetVisualDescendants().OfType<ContextMaintenance>().Single();
            Click(window, maintenance, label);
            await Wait(() => Equals(StatusText(maintenance), ExpectedStatus(command)));
            Assert.Equal(command == ContextCommand.Elide ? 1 : 0, session.ElideCount);
            Assert.Equal(command == ContextCommand.Elide ? 0 : 1, session.RebuildCount);
            Assert.Equal(command == ContextCommand.Elide ? new List<ContextRebuild>() : new List<ContextRebuild> { ExpectedMode(command) }, session.Modes);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task SuccessfulActionRereadsTheUsageReportAndFailuresDoNot()
    {
        using var session = new Fixture();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            model.Draft = "/c";
            await model.Send();
            window.UpdateLayout();
            var maintenance = window.GetVisualDescendants().OfType<ContextMaintenance>().Single();
            await Wait(() => StateText(maintenance) is { Length: > 0 });
            var initial = session.UsageReads;
            Assert.True(initial >= 1, "The page must have read usage once when it opened.");
            Click(window, maintenance, "Elide tool results");
            await Wait(() => Equals(StatusText(maintenance), "Tool results elided: 5 stubbed, 1000 → 400 tokens."));
            await Wait(() => session.UsageReads >= initial + 1);
            session.RebuildFailure = new InvalidOperationException("agent-secret-detail");
            var before = session.UsageReads;
            Click(window, maintenance, "Rebuild context");
            await Wait(() => Equals(StatusText(maintenance), "Context maintenance failed. Saved messages were not changed."));
            for (var i = 0; i < 10; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
            Assert.Equal(before, session.UsageReads);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task CompactWithZeroCountsReportsThatCompactionStarted()
    {
        using var session = new Fixture { CompactDone = (0, 0) };
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            model.Draft = "/c";
            await model.Send();
            window.UpdateLayout();
            var maintenance = window.GetVisualDescendants().OfType<ContextMaintenance>().Single();
            Click(window, maintenance, "Compact now");
            await Wait(() => Equals(StatusText(maintenance), "Compaction started."));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task PendingRebuildDisablesTheButtonsAndCancelShowsCancelled()
    {
        using var session = new Fixture();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            model.Draft = "/c";
            await model.Send();
            window.UpdateLayout();
            var maintenance = window.GetVisualDescendants().OfType<ContextMaintenance>().Single();
            session.HoldRebuild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Click(window, maintenance, "Rebuild context");
            await Wait(() => session.RebuildCount == 1 && Find(maintenance, "Rebuild context") is { IsEnabled: false });
            Assert.False(Find(maintenance, "Compact now")!.IsEnabled);
            Assert.False(Find(maintenance, "Clear compacted context")!.IsEnabled);
            Assert.False(Find(maintenance, "Elide tool results")!.IsEnabled);
            var cancel = Find(maintenance, "Cancel");
            Assert.NotNull(cancel);
            Assert.True(cancel!.IsVisible);
            Click(window, maintenance, "Cancel");
            await Wait(() => Equals(StatusText(maintenance), "Cancelled."));
            Assert.True(Find(maintenance, "Rebuild context")!.IsEnabled);
            Assert.False(Find(maintenance, "Cancel")!.IsVisible);
            Assert.True(session.SawCancellation);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(StatusCode.FailedPrecondition, "This agent does not allow context maintenance for this chat.")]
    [InlineData(StatusCode.Unimplemented, "This agent does not support context maintenance.")]
    public async Task RefusalsShowFixedMessagesAndNeverServerText(StatusCode code, string message)
    {
        using var session = new Fixture { RebuildFailure = new RpcException(new Status(code, "secret-detail")) };
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            model.Draft = "/c";
            await model.Send();
            window.UpdateLayout();
            var maintenance = window.GetVisualDescendants().OfType<ContextMaintenance>().Single();
            Click(window, maintenance, "Rebuild context");
            await Wait(() => Equals(StatusText(maintenance), message));
            var visible = window.GetVisualDescendants().OfType<TextBlock>().Where(b => b.IsVisible).Select(b => b.Text ?? "");
            Assert.DoesNotContain(visible, text => text.Contains("secret-detail"));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task SecondClickWhileRunningMakesNoSecondCall()
    {
        using var session = new Fixture();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            model.Draft = "/c";
            await model.Send();
            window.UpdateLayout();
            var maintenance = window.GetVisualDescendants().OfType<ContextMaintenance>().Single();
            session.HoldRebuild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Click(window, maintenance, "Rebuild context");
            await Wait(() => session.RebuildCount == 1 && Find(maintenance, "Rebuild context") is { IsEnabled: false });
            Click(window, maintenance, "Compact now");
            Click(window, maintenance, "Clear compacted context");
            Click(window, maintenance, "Elide tool results");
            Click(window, maintenance, "Rebuild context");
            window.UpdateLayout();
            Assert.Equal(1, session.RebuildCount);
            Assert.Equal(0, session.ElideCount);
            session.HoldRebuild.TrySetResult();
            await Wait(() => Equals(StatusText(maintenance), "Context rebuilt: 1200 → 400 tokens."));
            Assert.Equal(1, session.RebuildCount);
            Assert.Equal(0, session.ElideCount);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task TypedCompactOpensTheContextPageWithoutSendingATurn()
    {
        using var session = new Fixture { CompactDone = (0, 0) };
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            var count = model.Transcript.Count;
            model.Draft = "/compact";
            await model.Send();
            window.UpdateLayout();
            var diagnostics = $"status='{model.Status}' draft='{model.Draft}' canEdit={model.CanEditContext} visible={window.FindControl<Grid>("SettingsRoot")!.IsVisible}";
            Assert.True(window.FindControl<Grid>("SettingsRoot")!.IsVisible, diagnostics);
            var title = window.FindControl<TextBlock>("SettingsTitle")!;
            Assert.EndsWith("Context", title.Text);
            Assert.Empty(model.Draft);
            var maintenance = window.GetVisualDescendants().OfType<ContextMaintenance>().Single();
            await Wait(() => session.RebuildCount == 1 && Equals(StatusText(maintenance), "Compaction started."));
            Assert.Equal([ContextRebuild.Incremental], session.Modes);
            Assert.Equal(0, session.Sends);
            Assert.Equal(count, model.Transcript.Count);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task WithoutAMaintenanceSessionTheControlIsHidden()
    {
        using var session = new PlainFixture();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            model.Draft = "/c";
            await model.Send();
            window.UpdateLayout();
            var page = window.GetVisualDescendants().OfType<UsageSettings>().Single();
            var maintenance = page.GetVisualDescendants().OfType<ContextMaintenance>().Single();
            Assert.False(maintenance.IsEffectivelyVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task SwitchingPageCancelsThePendingRebuild()
    {
        using var session = new Fixture();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            model.Draft = "/c";
            await model.Send();
            window.UpdateLayout();
            var maintenance = window.GetVisualDescendants().OfType<ContextMaintenance>().Single();
            session.HoldRebuild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Click(window, maintenance, "Rebuild context");
            await Wait(() => session.RebuildCount == 1 && Find(maintenance, "Rebuild context") is { IsEnabled: false });
            Click(window, window.FindControl<StackPanel>("SettingsMenu")!.Children.OfType<Button>().Single(b => Equals(b.Content, "General")), null);
            await Wait(() => session.SawCancellation);
            await Wait(() => !Find(maintenance, "Cancel")!.IsVisible);
        }
        finally { window.Close(); }
    }

    private static string ExpectedStatus(ContextCommand command) => command switch
    {
        ContextCommand.Rebuild => "Context rebuilt: 1200 → 400 tokens.",
        ContextCommand.Compact => "Compaction finished: 900 → 350 tokens.",
        ContextCommand.Clear => "Compacted context cleared. The next request uses the full saved history.",
        _ => "Tool results elided: 5 stubbed, 1000 → 400 tokens."
    };

    private static ContextRebuild ExpectedMode(ContextCommand command) => command switch
    {
        ContextCommand.Compact => ContextRebuild.Incremental,
        ContextCommand.Clear => ContextRebuild.ClearOnly,
        _ => ContextRebuild.Full
    };

    private static string? StateText(ContextMaintenance maintenance) =>
        maintenance.GetVisualDescendants().OfType<TextBlock>()
            .Single(b => Equals(AutomationProperties.GetName(b), "Compaction state")).Text;

    private static string? StatusText(ContextMaintenance maintenance) =>
        maintenance.GetVisualDescendants().OfType<TextBlock>()
            .Single(b => Equals(AutomationProperties.GetName(b), "Context maintenance status")).Text;

    private static void Click(MainWindow window, Control scope, string? name)
    {
        var button = name is null ? scope as Button : Find(scope, name);
        Assert.NotNull(button);
        button!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.UpdateLayout();
    }

    private static Button? Find(Control scope, string name) =>
        scope.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => Equals(b.Content, name));

    private static async Task Wait(Func<bool> done)
    {
        for (var i = 0; i < 300; i++)
        {
            if (done()) return;
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(50);
        }
        Assert.Fail("The expected condition was not reached in time.");
    }

    private sealed class Fixture : IAgentSession, ITurnSession, IContextMaintenanceSession, IUsageSession
    {
        private readonly object gate = new();
        public int StateReads;
        public int ElideCount;
        public int RebuildCount;
        public int Sends;
        public int UsageReads;
        public bool SawCancellation;
        public (int Pre, int Post) CompactDone = (900, 350);
        public Exception? RebuildFailure;
        internal TaskCompletionSource? HoldRebuild;
        private readonly List<ContextRebuild> modes = [];

        public IReadOnlyList<ContextRebuild> Modes { get { lock (gate) return [.. modes]; } }
        public string PinnedConversation => "test";

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            var turns = new List<Agent.PersistedTurn> { new() { Id = "keep", Role = "user", Content = "keep" } };
            yield return new(false, turns);
        }

        public Task<CompactionState> ReadCompactionAsync(string chat, CancellationToken token)
        {
            Interlocked.Increment(ref StateReads);
            return Task.FromResult(new CompactionState(0, 3, 7, 2, 1200, 800, "secret-summary", false));
        }

        public Task<(int Pre, int Post, int Stubbed)> ElideAsync(string chat, CancellationToken token)
        {
            Interlocked.Increment(ref ElideCount);
            return Task.FromResult((1000, 400, 5));
        }

        public async IAsyncEnumerable<ContextProgress> RebuildAsync(string chat, ContextRebuild mode, [EnumeratorCancellation] CancellationToken token)
        {
            lock (gate) modes.Add(mode);
            Interlocked.Increment(ref RebuildCount);
            if (HoldRebuild is { } pending)
            {
                try { await pending.Task.WaitAsync(token); }
                catch (OperationCanceledException) { SawCancellation = true; throw; }
            }
            if (RebuildFailure is { } failure) throw failure;
            yield return new("Working…", false, false, 0, 0);
            var (pre, post) = mode == ContextRebuild.Full ? (1200, 400) : CompactDone;
            yield return new("", true, true, pre, post);
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token)
        {
            Interlocked.Increment(ref Sends);
            throw new NotSupportedException();
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public Task<Agent.GetTokenMetricsResponse> ReadTokenMetricsAsync(string preset, CancellationToken token) => throw new NotSupportedException();
        public Task<Agent.GetContextUsageResponse> ReadContextUsageAsync(string conversationId, CancellationToken token)
        {
            Interlocked.Increment(ref UsageReads);
            return Task.FromResult(new Agent.GetContextUsageResponse { TokensUsed = 500, ModelMax = 8000, Percent = 6.25 });
        }
        public void Dispose() { }
    }

    private sealed class PlainFixture : IAgentSession, ITurnSession
    {
        public string PinnedConversation => "test";

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            var turns = new List<Agent.PersistedTurn> { new() { Id = "keep", Role = "user", Content = "keep" } };
            yield return new(false, turns);
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) => throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
