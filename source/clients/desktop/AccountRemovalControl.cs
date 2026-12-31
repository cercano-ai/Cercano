using Avalonia.Controls;
using static Cercano.Desktop.SettingsUi;

namespace Cercano.Desktop;

public sealed partial class CloudAccounts
{
    private void AddRemoval(List<Control> rows, CloudAccount account, CancellationToken token)
    {
        if (workspace.LoginSession is not { CanLogin: true } session || session is not ICloudRemoval service) return;
        var remove = new Button { Content = "Remove account" };
        rows.Add(Row("Saved connection", "Shared by all clients of this agent.", ActionButton(remove, ActionKind.Danger)));
        var version = inventoryVersion;
        bool Current() => !token.IsCancellationRequested && workspace.LoginSession == session &&
            version == inventoryVersion && attempt == null;
        remove.Click += (_, _) =>
        {
            if (!Current()) return;
            var prompt = Text($"Remove {account.DisplayName} from {session.Address}? This removes the saved connection and its credential for all clients of this agent.", ink: "Body");
            var confirm = new Button { Content = "Confirm removal" };
            var keep = new Button { Content = "Keep account" };
            ShowReview(prompt, Flow(ActionButton(confirm, ActionKind.Danger), ActionButton(keep)));
            keep.Click += (_, _) => ClearReview();
            confirm.Click += async (_, _) =>
            {
                if (!Current() || !review.Children.Contains(prompt)) return;
                ClearReview();
                inventory.IsEnabled = chat.IsEnabled = claude.IsEnabled = false;
                status.Text = "Removing account…";
                bool removed = false;
                try { removed = await service.RemoveAccountAsync(account.Name, token); }
                catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or IOException or Grpc.Core.RpcException) { }
                if (!Current()) return;
                status.Text = removed ? "Account removed." : "Removal not confirmed. The profile may have changed and the credential may still be stored.";
                await LoadInventory(token);
                if (!token.IsCancellationRequested && session == workspace.LoginSession)
                    inventory.IsEnabled = chat.IsEnabled = claude.IsEnabled = true;
            };
        };
    }
}
