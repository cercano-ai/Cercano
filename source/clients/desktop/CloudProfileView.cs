using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static Cercano.Desktop.SettingsUi;

namespace Cercano.Desktop;

public sealed partial class CloudAccounts
{
    // Profile list on the left, the selected account's saved state and actions on the right.
    private Grid ProfileView(IReadOnlyList<CloudAccount> accounts, CancellationToken token)
    {
        var selected = accounts.FirstOrDefault(account => account.Name == selectedAccount)
            ?? accounts.FirstOrDefault(account => account.Active) ?? accounts[0];
        var list = Stack(6);
        var details = new Panel();
        var profiles = new List<(CloudAccount Account, RadioButton Choice, Control Detail)>();
        foreach (var account in accounts)
        {
            var detail = AccountDetail(account, token);
            details.Children.Add(detail);
            var text = $"{account.DisplayName}  ·  {account.Provider}" + (account.Active ? "  ·  Active" : "");
            var choice = new RadioButton
            {
                Classes = { "settings-profile" }, Content = new TextBlock { Classes = { "label" }, Text = text, TextWrapping = TextWrapping.Wrap }, GroupName = "cloud-profile",
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(choice, text);
            choice.IsCheckedChanged += (_, _) => { if (choice.IsChecked == true) Select(account); };
            profiles.Add((account, choice, detail));
            list.Children.Add(choice);
        }
        Select(selected);
        profiles.First(profile => profile.Account == selected).Choice.IsChecked = true;

        var left = Stack(10, Heading("Profiles"), list);
        var view = new Grid();
        view.Children.Add(left);
        view.Children.Add(details);
        bool? stacked = null;
        void Arrange(bool narrow)
        {
            if (stacked == narrow) return;
            stacked = narrow;
            view.ColumnDefinitions = new(narrow ? "*" : "224,24,*");
            view.RowDefinitions = new(narrow ? "Auto,22,Auto" : "Auto");
            Grid.SetColumn(details, narrow ? 0 : 2);
            Grid.SetRow(details, narrow ? 2 : 0);
        }
        Arrange(false);
        // Two columns do not fit beside the settings menu at the minimum window width.
        view.SizeChanged += (_, e) => Arrange(e.NewSize.Width < 620);
        return view;

        void Select(CloudAccount account)
        {
            if (selectedAccount != account.Name) ClearReview();
            selectedAccount = account.Name;
            foreach (var profile in profiles) profile.Detail.IsVisible = profile.Account == account;
        }
    }

    private StackPanel AccountDetail(CloudAccount account, CancellationToken token)
    {
        var rows = new List<Control>();
        AddRename(rows, account, token);
        rows.Add(Row("Provider", "", Text(account.Provider, ink: "Body")));
        AddActivation(rows, account, token);
        AddKeyEntry(rows, account, token);
        AddRemoval(rows, account, token);
        var detail = Stack(22, Group("Account", [.. rows]));
        AddQuality(detail, account, token);
        AddCatalog(detail, account, token);
        return detail;
    }
}
