using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Grpc.Core;

namespace Cercano.Desktop;

public sealed partial class WorkspaceViewModel
{
    internal Action? OpenSetup { get; set; }
    internal string AgentAddress => endpoint;
}

internal sealed class ProcessingModeSettings : UserControl, ISettingsPage
{
    private static readonly (string Key, string Label, string Detail)[] Modes =
    [
        ("cloud_only", "Cloud", "All model work goes to the cloud."),
        ("cloud_primary", "Cloud + local helpers", "Main work goes to the cloud. Local models handle background tasks."),
        ("open_primary", "Local + cloud fallback", "Main work runs locally. The agent can send work to the cloud if needed."),
        ("open_only", "Local only", "Use the agent’s local runtime without cloud fallback.")
    ];
    private readonly WorkspaceViewModel workspace;
    private readonly ComboBox picker = new() { ItemsSource = Modes.Select(m => m.Label).ToArray(), MinWidth = 260 };
    private readonly Button review = new() { Content = "Review change" };
    private readonly StackPanel confirmation = new() { Spacing = 10 };
    private readonly TextBlock detail = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private int revision;
    private int saved = -1;
    private Action? beginReview;

    public ProcessingModeSettings(WorkspaceViewModel workspace)
    {
        this.workspace = workspace;
        AutomationProperties.SetName(picker, "Processing mode");
        Content = new StackPanel { Spacing = 16, Children =
        {
            new TextBlock { Text = "Where to run models", FontSize = 26 },
            new TextBlock { Text = "This setting affects all clients on the agent. Local means the agent’s configured runtime, not necessarily this computer.", TextWrapping = TextWrapping.Wrap },
            picker, detail, review, confirmation, status,
            new TextBlock { Text = "For cloud access, configure Cloud accounts and Routing. For local models, check Runtime and Local models.", TextWrapping = TextWrapping.Wrap }
        }};
        picker.SelectionChanged += (_, _) => Update();
        review.Click += (_, _) => beginReview?.Invoke();
    }

    private void Update()
    {
        int index = picker.SelectedIndex;
        detail.Text = index < 0 ? "" : Modes[index].Detail;
        review.IsEnabled = picker.IsEnabled && index >= 0 && saved != index;
    }

    public async Task RefreshAsync(CancellationToken token)
    {
        var version = ++revision;
        var scope = workspace.CaptureGeneralScope();
        bool Current() => version == revision && !token.IsCancellationRequested && !scope.Lifetime.IsCancellationRequested &&
            scope.Matches(workspace.CaptureGeneralScope());
        beginReview = null;
        review.IsVisible = false;
        confirmation.Children.Clear();
        picker.IsEnabled = review.IsEnabled = false;
        picker.SelectedIndex = saved = -1;
        status.Text = "Processing mode unavailable.";
        if (!Current() || scope.Viewing || scope.Session is not IGeneralConfigSession session) return;
        var address = workspace.AgentAddress;
        using var read = CancellationTokenSource.CreateLinkedTokenSource(token, scope.Lifetime);
        try
        {
            var config = await session.ReadGeneralConfigAsync(read.Token);
            if (!Current()) return;
            saved = Array.FindIndex(Modes, m => m.Key == config.LocusMode);
            if (saved < 0) return;
            picker.SelectedIndex = saved;
            if (session.IsPinned || string.IsNullOrWhiteSpace(address))
            {
                status.Text = "Read only for this session.";
                return;
            }
            status.Text = $"Current mode on {address}: {Modes[saved].Label}";
            picker.IsEnabled = true;
            Update();
            review.IsVisible = true;
            beginReview = Review;
        }
        catch (Exception e) when (ReadFailure(e)) { }

        void Review()
        {
            if (!Current() || !review.IsEnabled || session.IsPinned) return;
            int target = picker.SelectedIndex;
            int previous = saved;
            picker.IsEnabled = review.IsEnabled = false;
            var confirm = new Button { Content = "Confirm change" };
            var cancel = new Button { Content = "Cancel" };
            confirmation.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
                Text = $"Change {address} from {Modes[previous].Label} to {Modes[target].Label} for all clients? {Modes[target].Detail}" });
            confirmation.Children.Add(cancel);
            confirmation.Children.Add(confirm);
            bool Consume()
            {
                if (!Current() || !confirmation.Children.Contains(confirm)) return false;
                confirmation.Children.Clear();
                return true;
            }
            cancel.Click += (_, _) =>
            {
                if (!Consume()) return;
                picker.SelectedIndex = previous;
                picker.IsEnabled = true;
                Update();
            };
            confirm.Click += async (_, _) =>
            {
                if (!Consume()) return;
                using var request = CancellationTokenSource.CreateLinkedTokenSource(token, scope.Lifetime);
                status.Text = "Checking the current mode…";
                var mode = Modes[target];
                try
                {
                    var before = await session.ReadGeneralConfigAsync(request.Token);
                    if (!Current()) return;
                    if (before.LocusMode != Modes[previous].Key || session.IsPinned || workspace.AgentAddress != address || picker.SelectedIndex != target)
                    {
                        status.Text = "Settings changed. Reopen setup to review the current mode.";
                        return;
                    }
                    status.Text = "Saving…";
                    var result = await session.UpdateGeneralConfigAsync(new() { LocusMode = mode.Key }, request.Token);
                    if (!Current()) return;
                    if (result.Success && (await session.ReadGeneralConfigAsync(request.Token)).LocusMode == mode.Key)
                    {
                        if (!Current()) return;
                        saved = target;
                        status.Text = $"Saved on {address}: {mode.Label}";
                        picker.IsEnabled = true;
                        Update();
                        return;
                    }
                }
                catch (Exception e) when (ReadFailure(e)) { }
                if (Current()) status.Text = "Change not confirmed. Reopen setup to check the current mode.";
            };
        }
    }

    private static bool ReadFailure(Exception e) => e is RpcException or IOException or OperationCanceledException or InvalidOperationException;
}
