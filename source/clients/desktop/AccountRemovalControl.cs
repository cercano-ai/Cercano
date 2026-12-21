using Avalonia.Controls;
using Avalonia.Media;

namespace Cercano.Desktop;

public sealed partial class CloudAccounts
{
    private void AddRemoval(CloudAccount account, CancellationToken token)
    {
        if (workspace.LoginSession is not { CanLogin: true } session || session is not ICloudRemoval service) return;
        var remove = new Button { Content = "Remove account" };
        inventory.Children.Add(remove);
        bool Current() => !token.IsCancellationRequested && workspace.LoginSession == session &&
            inventory.Children.Contains(remove) && attempt == null;
        remove.Click += (_, _) =>
        {
            if (!Current()) return;
            review.Children.Clear();
            review.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
                Text = $"Remove {account.Name} from {session.Address}? This removes the saved connection and its credential for all clients of this agent." });
            var confirm = new Button { Content = "Confirm removal" };
            var keep = new Button { Content = "Keep account" };
            review.Children.Add(confirm);
            review.Children.Add(keep);
            keep.Click += (_, _) => review.Children.Clear();
            confirm.Click += async (_, _) =>
            {
                if (!Current() || !review.Children.Contains(confirm)) return;
                review.Children.Clear();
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
