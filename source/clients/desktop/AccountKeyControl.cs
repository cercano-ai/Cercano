using Avalonia.Controls;
using static Cercano.Desktop.SettingsUi;

namespace Cercano.Desktop;

public sealed partial class CloudAccounts
{
    private void ClearReview()
    {
        foreach (var field in review.Children.OfType<TextBox>()) field.Text = "";
        review.Children.Clear();
        reviewCard.IsVisible = false;
    }

    private void ShowReview(params Control[] content)
    {
        ClearReview();
        review.Children.AddRange(content);
        reviewCard.IsVisible = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => reviewCard.BringIntoView(), Avalonia.Threading.DispatcherPriority.Background);
    }

    private void AddKeyEntry(List<Control> rows, CloudAccount account, CancellationToken token)
    {
        if (!account.AcceptsKey || string.IsNullOrWhiteSpace(account.Name) ||
            workspace.LoginSession is not { CanLogin: true } session || session is not IAgentSession service) return;
        var edit = new Button { Content = "Set API key…" };
        rows.Add(Row("API key", "Stored by the agent.", ActionButton(edit)));
        var version = inventoryVersion;
        bool Current() => !token.IsCancellationRequested && session == workspace.LoginSession &&
            session.CanLogin && version == inventoryVersion && attempt == null;
        edit.Click += (_, _) =>
        {
            if (!Current() || !inventory.IsEnabled) return;
            var field = new TextBox { PlaceholderText = "New API key", PasswordChar = '•', IsUndoEnabled = false };
            var save = new Button { Content = "Save API key" };
            var discard = new Button { Content = "Cancel key entry" };
            Avalonia.Automation.AutomationProperties.SetName(field, "New API key");
            var prompt = Text($"Set the key for {account.DisplayName} on {session.Address}. This replaces any saved key for all clients. If no primary account is valid, this account becomes primary. Use only a trusted connection.", ink: "Body");
            ShowReview(prompt, field, Flow(ActionButton(save, ActionKind.Primary), ActionButton(discard)));
            discard.Click += (_, _) => { if (review.Children.Contains(prompt)) ClearReview(); };
            save.Click += async (_, _) =>
            {
                if (!Current() || !review.Children.Contains(prompt)) return;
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
