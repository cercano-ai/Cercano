using Avalonia.Controls;
using static Cercano.Desktop.SettingsUi;

namespace Cercano.Desktop;

public sealed partial class CloudAccounts
{
    // The terminal activates on explicit selection without a confirmation step
    // (source/clients/cli/internal/ui/wizard_accounts.go confirmCloudAccount and
    // source/clients/cli/internal/slash/config.go /cloud use), so the desktop
    // activates immediately on this single explicit click.
    private void AddActivation(List<Control> rows, CloudAccount account, CancellationToken token)
    {
        if (account.Active)
        {
            rows.Add(Row("Status", "", Label("● Active", "Lime")));
            return;
        }
        if (workspace.LoginSession is not { CanLogin: true } session || session is not ICloudActivation service) return;
        var activate = new Button { Content = "Set active" };
        rows.Add(Row("Status", "Not the active account.", ActionButton(activate)));
        var version = inventoryVersion;
        bool Current() => !token.IsCancellationRequested && workspace.LoginSession == session &&
            version == inventoryVersion && attempt == null;
        activate.Click += async (_, _) =>
        {
            if (!Current()) return;
            inventory.IsEnabled = chat.IsEnabled = claude.IsEnabled = false;
            status.Text = "Activating account…";
            bool activated = false;
            try { activated = await service.ActivateAsync(account.Name, token); }
            catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or IOException or Grpc.Core.RpcException) { }
            if (!Current()) return;
            status.Text = activated ? "Account activated." : "Activation not confirmed. The profile may have changed.";
            await LoadInventory(token);
            if (!token.IsCancellationRequested && session == workspace.LoginSession)
                inventory.IsEnabled = chat.IsEnabled = claude.IsEnabled = true;
        };
    }
}
