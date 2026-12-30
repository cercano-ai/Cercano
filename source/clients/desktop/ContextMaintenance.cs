using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Grpc.Core;

namespace Cercano.Desktop;

public enum ContextCommand { Rebuild, Compact, Clear, Elide }

// Context maintenance controls for the Context settings page. One action at a
// time; exceptions and agent-supplied details are never shown, only the fixed
// messages below (same refusal handling as ContextEditor).
internal sealed class ContextMaintenance : StackPanel
{
    private static readonly (ContextCommand Command, string Label)[] Actions =
    [
        (ContextCommand.Rebuild, "Rebuild context"),
        (ContextCommand.Compact, "Compact now"),
        (ContextCommand.Clear, "Clear compacted context"),
        (ContextCommand.Elide, "Elide tool results")
    ];

    private readonly WorkspaceViewModel workspace;
    private readonly TextBlock stateLine = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button cancel = new() { Content = "Cancel", IsVisible = false };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Dictionary<ContextCommand, Button> buttons = [];
    private int version;
    private CancellationToken page;
    private CancellationTokenSource? running;

    // Raised after a maintenance action completes successfully so the page can
    // re-read its context usage report; these actions change usage on the agent.
    internal event Action? ActionCompleted;

    internal ContextMaintenance(WorkspaceViewModel workspace)
    {
        this.workspace = workspace;
        Spacing = 10;
        var row = SettingsUi.Flow();
        foreach (var (command, label) in Actions)
        {
            var button = new Button { Content = label };
            buttons[command] = button;
            button.Click += (_, _) => _ = RunAsync(command);
            row.Children.Add(SettingsUi.ActionButton(button));
        }
        row.Children.Add(SettingsUi.ActionButton(cancel, "Muted"));
        Children.Add(SettingsUi.Heading("Context maintenance"));
        Children.Add(SettingsUi.Card(SettingsUi.Stack(12,
            SettingsUi.Text("Rebuild, compact, clear or elide the agent's context for this chat. Saved messages are never deleted."),
            SettingsUi.Ink(stateLine), row, SettingsUi.Ink(status, "Body"))));
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(stateLine, "Compaction state");
        AutomationProperties.SetName(status, "Context maintenance status");
        cancel.Click += (_, _) => Cancel();
    }

    // Called from the page's RefreshAsync and StopReading paths. A canceled
    // token means the page is hidden or closing: drop everything in flight.
    internal void Reset(CancellationToken token)
    {
        version++;
        page = token;
        if (running is { } previous)
        {
            running = null;
            Cancel(previous);
        }
        status.Text = "";
        SetBusy(false);
        IsVisible = !token.IsCancellationRequested && workspace.CanEditContext &&
            workspace.CaptureUsageScope(true).Session is IContextMaintenanceSession;
        if (IsVisible) _ = ReadStateAsync(version);
    }

    internal async Task RunAsync(ContextCommand command)
    {
        var scope = workspace.CaptureUsageScope(true);
        if (!IsVisible || !page.CanBeCanceled || page.IsCancellationRequested) return;
        if (scope.Session is not IContextMaintenanceSession service || scope.Chat is not { } chat) return;
        if (buttons.Values.Any(button => !button.IsEnabled)) return;
        var attempt = ++version;
        bool Current() => attempt == version && !page.IsCancellationRequested &&
            !scope.Lifetime.IsCancellationRequested && scope.Matches(workspace.CaptureUsageScope(true)) &&
            workspace.CanEditContext;
        if (!Current()) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(page, scope.Lifetime);
        running = linked;
        SetBusy(true);
        status.Text = command switch
        {
            ContextCommand.Rebuild => "Rebuilding context…",
            ContextCommand.Compact => "Compacting…",
            ContextCommand.Clear => "Clearing compacted context…",
            _ => "Eliding tool results…"
        };
        try
        {
            if (command == ContextCommand.Elide)
            {
                var (pre, post, stubbed) = await service.ElideAsync(chat.Id, linked.Token);
                if (!Current()) return;
                status.Text = $"Tool results elided: {stubbed} stubbed, {pre} → {post} tokens.";
            }
            else
            {
                var mode = command switch
                {
                    ContextCommand.Compact => ContextRebuild.Incremental,
                    ContextCommand.Clear => ContextRebuild.ClearOnly,
                    _ => ContextRebuild.Full
                };
                await foreach (var progress in service.RebuildAsync(chat.Id, mode, linked.Token))
                {
                    if (!Current()) return;
                    status.Text = progress.Done ? Finished(command, progress) : progress.Line;
                }
            }
            if (Current()) { await ReadStateAsync(version); ActionCompleted?.Invoke(); }
        }
        catch (Exception error) when (error is RpcException or IOException or InvalidOperationException
            or OperationCanceledException)
        {
            if (Current()) status.Text = Message(error);
        }
        finally
        {
            if (running == linked) running = null;
            if (version == attempt) SetBusy(false);
        }
    }

    private async Task ReadStateAsync(int attempt)
    {
        var scope = workspace.CaptureUsageScope(true);
        if (scope.Session is not IContextMaintenanceSession service || scope.Chat is not { } chat) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(page, scope.Lifetime);
        try
        {
            var state = await service.ReadCompactionAsync(chat.Id, linked.Token);
            if (attempt != version || page.IsCancellationRequested) return;
            stateLine.Text = $"Compacted: {state.FrozenTurns} turns in {state.CompactedSegments} segments · " +
                $"live: {state.LiveTurns} turns · saved {state.RawTokens} tokens, sent {state.SentTokens}" +
                (state.Compacting ? " · compacting now" : "");
        }
        catch (Exception error) when (error is RpcException or IOException or InvalidOperationException
            or OperationCanceledException)
        {
            if (attempt == version && !page.IsCancellationRequested)
                stateLine.Text = "Compaction state is not available.";
        }
    }

    private static string Finished(ContextCommand command, ContextProgress progress) => command switch
    {
        ContextCommand.Rebuild => $"Context rebuilt: {progress.PreTokens} → {progress.PostTokens} tokens.",
        ContextCommand.Compact when progress.PreTokens == 0 && progress.PostTokens == 0 => "Compaction started.",
        ContextCommand.Compact => $"Compaction finished: {progress.PreTokens} → {progress.PostTokens} tokens.",
        _ => "Compacted context cleared. The next request uses the full saved history."
    };

    private static string Message(Exception error) => error switch
    {
        OperationCanceledException => "Cancelled.",
        RpcException { StatusCode: StatusCode.FailedPrecondition } =>
            "This agent does not allow context maintenance for this chat.",
        RpcException { StatusCode: StatusCode.Unimplemented } =>
            "This agent does not support context maintenance.",
        _ => "Context maintenance failed. Saved messages were not changed."
    };

    private void SetBusy(bool busy)
    {
        foreach (var button in buttons.Values) button.IsEnabled = !busy;
        cancel.IsVisible = busy;
    }

    private void Cancel() => Cancel(running);

    private static void Cancel(CancellationTokenSource? source)
    {
        try { source?.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
