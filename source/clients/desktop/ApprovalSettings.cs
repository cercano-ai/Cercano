using Avalonia.Controls;
using Avalonia.Layout;
using Grpc.Core;
using static Cercano.Desktop.SettingsUi;

namespace Cercano.Desktop;

public interface IApprovalSession
{
    string Address { get; }
    Task<string> ReadApprovalAsync(CancellationToken token);
    Task<bool> WriteApprovalAsync(string mode, CancellationToken token);
}

public sealed partial class AgentSession : IApprovalSession
{
    async Task<string> IApprovalSession.ReadApprovalAsync(CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException();
        using var call = client.GetPermissionModeAsync(new(), deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: token);
        return (await call.ResponseAsync.ConfigureAwait(false)).Mode;
    }

    async Task<bool> IApprovalSession.WriteApprovalAsync(string mode, CancellationToken token)
    {
        if (viewer || mode is not ("strict" or "permissive" or "bypass")) throw new InvalidOperationException();
        token.ThrowIfCancellationRequested();
        using var call = client.SetPermissionModeAsync(new() { Mode = mode }, deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: token);
        return (await call.ResponseAsync.ConfigureAwait(false)).Ok;
    }
}

public sealed partial class GeneralSettings
{
    private static readonly string[] ApprovalModes = ["strict", "permissive", "bypass"];
    private readonly ComboBox approval = Choice(new() { Name = "ApprovalMode", ItemsSource = new[] { "Strict", "Permissive", "Bypass" } });
    private readonly Button review = ActionButton(new() { Content = "Review change" }, "Cyan"),
        confirm = ActionButton(new() { Content = "Confirm change" }, "Gold", "Create"), cancel = ActionButton(new() { Content = "Cancel" }, "Body");
    private readonly TextBlock approvalStatus = Text("");
    private WorkspaceViewModel approvalWorkspace = null!;
    private GeneralScope approvalScope;
    private int approvalVersion;
    private string? currentMode, proposedMode;

    private Control ApprovalGroup(WorkspaceViewModel workspace)
    {
        approvalWorkspace = workspace;
        approval.SelectionChanged += (_, _) => review.IsEnabled = approval.IsEnabled && SelectedMode != null && SelectedMode != currentMode;
        review.Click += (_, _) =>
        {
            if (!review.IsEnabled || !Current(approvalVersion) || SelectedMode is not { } next || approvalScope.Session is not IApprovalSession session) return;
            proposedMode = next;
            approval.IsEnabled = review.IsVisible = false;
            confirm.IsVisible = cancel.IsVisible = true;
            var effect = next switch
            {
                "strict" => "Ask before writes and high-risk operations.",
                "permissive" => "Allow writes without a prompt. Ask before high-risk operations.",
                _ => "Tools can run commands and delete files without approval. Explicit human handoffs still require a response."
            };
            approvalStatus.Text = $"Change {session.Address} from {currentMode} to {next} for all clients? {effect}";
        };
        cancel.Click += (_, _) => { if (proposedMode != null) DisplayMode(currentMode!); };
        confirm.Click += async (_, _) =>
        {
            if (proposedMode is { } next && Current(approvalVersion)) await LoadApprovalAsync(next);
        };
        ClearApproval();
        return Group("Tool approvals", Row("Approval mode", "This setting affects all clients connected to the agent.", approval),
            Stack(10, approvalStatus, Flow(review, cancel, confirm)));
    }

    private string? SelectedMode => approval.SelectedIndex is >= 0 and < 3 ? ApprovalModes[approval.SelectedIndex] : null;
    private bool Current(int version) => version == approvalVersion && !shellToken.IsCancellationRequested &&
        !approvalScope.Lifetime.IsCancellationRequested && approvalScope.Matches(approvalWorkspace.CaptureGeneralScope());

    private void CheckApprovalScope(WorkspaceViewModel workspace)
    {
        if (!approvalScope.Matches(workspace.CaptureGeneralScope())) ClearApproval();
    }

    private void ClearApproval()
    {
        approvalVersion++;
        currentMode = proposedMode = null;
        approval.SelectedIndex = -1;
        approval.IsEnabled = review.IsEnabled = confirm.IsVisible = cancel.IsVisible = false;
        review.IsVisible = true;
        approvalStatus.Text = "Refresh to check approval mode.";
    }

    private void DisplayMode(string mode, string note = "")
    {
        proposedMode = null;
        confirm.IsVisible = cancel.IsVisible = false;
        review.IsVisible = true;
        currentMode = mode;
        approval.SelectedIndex = Array.IndexOf(ApprovalModes, mode);
        approval.IsEnabled = approval.SelectedIndex >= 0;
        review.IsEnabled = false;
        approvalStatus.Text = approval.IsEnabled ? $"{note}Last checked: {mode}." : "Unknown approval mode. Changes disabled.";
    }

    private async Task LoadApprovalAsync(string? target = null)
    {
        var expected = currentMode;
        ClearApproval();
        var version = approvalVersion;
        approvalScope = approvalWorkspace.CaptureGeneralScope();
        if (!Current(version) || approvalScope.Viewing || approvalScope.Session is not IApprovalSession session) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(shellToken, approvalScope.Lifetime);
        var token = request.Token;
        approvalStatus.Text = "Checking approval mode…";
        try
        {
            var mode = await session.ReadApprovalAsync(token);
            if (!Current(version)) return;
            if (target == null) { DisplayMode(mode); return; }
            // SetPermissionMode has no compare-and-set. Reject a known stale confirmation.
            if (mode != expected) { DisplayMode(mode, "Mode changed. Review again. "); return; }
            var accepted = await session.WriteApprovalAsync(target, token);
            if (!Current(version)) return;
            var actual = await session.ReadApprovalAsync(token);
            if (Current(version)) DisplayMode(actual, accepted && actual == target ? "Change verified. " : "Change not verified. ");
        }
        catch (Exception e) when (e is RpcException or IOException or InvalidOperationException or OperationCanceledException)
        {
            if (Current(version)) approvalStatus.Text = "Could not verify approval mode. Refresh before trying again.";
        }
    }
}
