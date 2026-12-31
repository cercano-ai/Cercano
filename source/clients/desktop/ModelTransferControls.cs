using Avalonia.Controls;
using Avalonia.Layout;

namespace Cercano.Desktop;

public sealed partial class LocalModelsSettings
{
    // Keep paths, download URLs and catalog identifiers out of the display rows.
    private readonly Dictionary<Row, Agent.RuntimeModel> targets = new(ReferenceEqualityComparer.Instance);
    private readonly StackPanel transferPanel = new() { Spacing = 6 };
    private readonly TextBlock transferResult = Label("");

    private void ShowTransfers()
    {
        transferPanel.Children.Clear();
        if (!Current() || scope.Session is not IModelTransfer service || inventory.SelectedItem is not Row row ||
            !targets.TryGetValue(row, out var target) || string.IsNullOrWhiteSpace(target.Id) || row.Runtime == "Other") return;
        var version = revision;
        bool CurrentChoice(Button button) => version == revision && Current() && !reading && !saving &&
            ReferenceEquals(row, inventory.SelectedItem) && transferPanel.Children.Contains(button);
        void Offer(string title, ModelAction action)
        {
            var button = SettingsUi.ActionButton(new() { Content = title }, action switch
            {
                ModelAction.Delete => ActionKind.Danger,
                ModelAction.Download => ActionKind.Primary,
                _ => ActionKind.Secondary
            });
            transferPanel.Children.Add(button);
            button.Click += async (_, _) =>
            {
                if (!CurrentChoice(button)) return;
                if (action != ModelAction.Delete)
                {
                    await Transfer(service, target, action);
                    return;
                }
                transferPanel.Children.Clear();
                var confirm = SettingsUi.ActionButton(new() { Content = "Delete permanently" }, ActionKind.Danger);
                var cancel = SettingsUi.ActionButton(new() { Content = "Keep files" });
                transferPanel.Children.Add(Label($"Delete {row.Name} ({row.Runtime}) from {service.Address}? All parts of this download will be removed for every client of this agent. This cannot be undone.", 15, "Body"));
                transferPanel.Children.Add(cancel);
                transferPanel.Children.Add(confirm);
                cancel.Click += (_, _) => { if (CurrentChoice(cancel)) ShowTransfers(); };
                confirm.Click += async (_, _) => { if (CurrentChoice(confirm)) await Transfer(service, target, action); };
            };
        }
        if (target.DownloadState == "downloading") Offer("Cancel download", ModelAction.Cancel);
        if (target.DownloadState is "not_downloaded" or "failed" or "cancelled")
            Offer(target.DownloadState == "not_downloaded" ? "Download" : "Retry download", ModelAction.Download);
        if (target.DownloadState is "downloaded" or "failed" or "cancelled" && target.DownloadUrl.Length > 0)
        {
            if (row.Name == "Unnamed model" || targets.Keys.Count(r => r.Name == row.Name && r.Runtime == row.Runtime) != 1)
                transferPanel.Children.Add(Label("Cannot identify this model uniquely for deletion."));
            else Offer("Delete…", ModelAction.Delete);
        }
    }

    private async Task Transfer(IModelTransfer service, Agent.RuntimeModel target, ModelAction action)
    {
        var version = revision;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(page, scope.Lifetime);
        saving = true;
        transferPanel.Children.Clear();
        UpdateActions();
        transferResult.Text = "Waiting for the agent…";
        bool accepted;
        try { accepted = await service.TransferAsync(action, target, request.Token); }
        catch (Exception error) when (LocalModelTiers.IsReadError(error)) { accepted = false; }
        finally { saving = false; UpdateActions(); }
        if (version != revision || !Current()) return;
        await RefreshAsync(page);
        if (revision != version + 1 || !Current()) return;
        transferResult.Text = !accepted ? "Action not confirmed. Check the inventory before trying again." : action switch
        {
            ModelAction.Delete => "The agent confirmed deletion.",
            ModelAction.Cancel => "The agent accepted the cancellation request.",
            _ => "Download accepted. Refresh to check progress."
        };
    }
}
