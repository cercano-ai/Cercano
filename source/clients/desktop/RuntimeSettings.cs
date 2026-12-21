using Avalonia.Controls;
using Grpc.Core;

namespace Cercano.Desktop;

internal interface IRuntimeProbe
{
    Task<bool> ReadyAsync(string runtime, CancellationToken token);
}

public sealed partial class AgentSession : IRuntimeProbe
{
    async Task<bool> IRuntimeProbe.ReadyAsync(string runtime, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        using var call = client.GetOpenRuntimeStatusAsync(new() { Runtime = runtime },
            deadline: DateTime.UtcNow.AddSeconds(3), cancellationToken: request.Token);
        var status = (await call.ResponseAsync.ConfigureAwait(false)).Status;
        return status is { Ok: true } && status.Runtime == runtime;
    }
}

internal static class RuntimeConfig
{
    internal static readonly string[] Names = ["ollama", "llama_server", "mistralrs"];

    internal static async Task<bool> ApplyAsync(IGeneralConfigSession session, string previous, string target, CancellationToken token)
    {
        if (session.IsPinned || !Names.Contains(previous) || !Names.Contains(target) || previous == target) return false;
        if (target != "ollama" && (session is not IRuntimeProbe probe || !await probe.ReadyAsync(target, token))) return false;
        token.ThrowIfCancellationRequested();
        var result = await session.UpdateGeneralConfigAsync(new() { OpenRuntime = target }, token);
        return result.Success && (await session.ReadGeneralConfigAsync(token)).OpenRuntime == target;
    }
}

internal sealed class RuntimeSettings : UserControl, ISettingsPage
{
    private readonly WorkspaceViewModel workspace;
    private readonly ComboBox runtime = new() { ItemsSource = RuntimeConfig.Names };
    private readonly Button apply = new() { Content = "Save runtime" };
    private readonly TextBlock status = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private string? previous;
    private GeneralScope scope;
    private CancellationToken page;

    public RuntimeSettings(WorkspaceViewModel workspace)
    {
        this.workspace = workspace;
        Content = new StackPanel { Spacing = 14, Children = {
            new TextBlock { Text = "Runtime", FontSize = 24 },
            new TextBlock { Text = "Open-weight runtime on the selected agent" }, runtime,
            new TextBlock { Text = "Changes require an agent restart. Saving does not restart the agent.",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap }, apply, status } };
        runtime.SelectionChanged += (_, _) => UpdateButton();
        apply.Click += async (_, _) => await RunAsync(true);
    }

    private void UpdateButton() => apply.IsEnabled = runtime.IsEnabled && previous != null &&
        runtime.SelectedItem is string target && target != previous;

    public Task RefreshAsync(CancellationToken token)
    {
        scope = workspace.CaptureGeneralScope();
        page = token;
        return RunAsync(false);
    }

    private async Task RunAsync(bool save)
    {
        var captured = scope;
        var token = page;
        bool Current() => token == page && !token.IsCancellationRequested && !captured.Lifetime.IsCancellationRequested &&
            captured.Matches(workspace.CaptureGeneralScope());
        if (save && (!apply.IsEnabled || !Current())) return;
        var target = runtime.SelectedItem as string;
        runtime.IsEnabled = apply.IsEnabled = false;
        status.Text = "Runtime unavailable.";
        if (!save) runtime.SelectedIndex = -1;
        if (!Current() || captured.Viewing || captured.Session is not IGeneralConfigSession session) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, captured.Lifetime);
        try
        {
            status.Text = save ? "Checking runtime…" : "Reading runtime…";
            if (save)
            {
                var applied = await RuntimeConfig.ApplyAsync(session, previous!, target!, request.Token);
                if (!Current()) return;
                if (!applied)
                {
                    status.Text = "Change not confirmed. Check runtime setup and reopen this page.";
                    return;
                }
                previous = target;
                status.Text = "Saved. Restart the agent to use the new runtime.";
            }
            else
            {
                var config = await session.ReadGeneralConfigAsync(request.Token);
                if (!Current()) return;
                if (!RuntimeConfig.Names.Contains(config.OpenRuntime)) { status.Text = "Unsupported runtime."; return; }
                runtime.SelectedItem = previous = config.OpenRuntime;
                status.Text = session.IsPinned ? "This session cannot restart the agent. Runtime is read only." : "";
            }
            runtime.IsEnabled = !session.IsPinned;
            UpdateButton();
        }
        catch (Exception e) when (e is RpcException or IOException or OperationCanceledException or InvalidOperationException)
        {
            if (Current()) status.Text = save ? "Change not confirmed. Reopen this page to check." : "Runtime unavailable.";
        }
    }
}
