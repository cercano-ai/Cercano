using Avalonia.Controls;
using Avalonia.Media;

namespace Cercano.Desktop;

public sealed partial class CloudAccounts
{
    private void ClearReview()
    {
        foreach (var field in review.Children.OfType<TextBox>()) field.Text = "";
        review.Children.Clear();
    }

    private void AddKeyEntry(CloudAccount account, CancellationToken token)
    {
        if (!account.AcceptsKey || string.IsNullOrWhiteSpace(account.Name) ||
            workspace.LoginSession is not { CanLogin: true } session || session is not IAgentSession service) return;
        var edit = new Button { Content = "Set API key…" };
        inventory.Children.Add(edit);
        bool Current() => !token.IsCancellationRequested && session == workspace.LoginSession &&
            session.CanLogin && inventory.Children.Contains(edit) && attempt == null;
        edit.Click += (_, _) =>
        {
            if (!Current() || !inventory.IsEnabled) return;
            ClearReview();
            var field = new TextBox { PlaceholderText = "New API key", PasswordChar = '•', IsUndoEnabled = false };
            var save = new Button { Content = "Save API key" };
            var discard = new Button { Content = "Cancel key entry" };
            review.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
                Text = $"Set the key for {account.Name} on {session.Address}. This replaces any saved key for all clients. If no primary account is valid, this account becomes primary. Use only a trusted connection." });
            review.Children.Add(field);
            review.Children.Add(save);
            review.Children.Add(discard);
            discard.Click += (_, _) => { if (review.Children.Contains(discard)) ClearReview(); };
            save.Click += async (_, _) =>
            {
                if (!Current() || !review.Children.Contains(save)) return;
                var key = field.Text;
                if (string.IsNullOrWhiteSpace(key)) { status.Text = "Enter an API key."; return; }
                ClearReview();
                inventory.IsEnabled = chat.IsEnabled = claude.IsEnabled = false;
                status.Text = "Saving key…";
                var saved = false;
                try
                {
                    await service.SetCloudProfileKeyAsync(account.Name, key, token);
                    saved = true;
                }
                catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or IOException or Grpc.Core.RpcException) { }
                if (!Current()) return;
                status.Text = saved ? "Key saved." : "Update not confirmed. The agent may have saved the key.";
                await LoadInventory(token);
                if (!token.IsCancellationRequested && session == workspace.LoginSession)
                    inventory.IsEnabled = chat.IsEnabled = claude.IsEnabled = session.CanLogin;
            };
            field.Focus();
        };
    }
}
