using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using static Cercano.Desktop.SettingsUi;

namespace Cercano.Desktop;

public sealed partial class CloudAccounts
{
    // Unsaved model choices survive an inventory reload caused by another action on the page.
    private readonly Dictionary<string, (CloudQuality Saved, CloudQuality Draft)> qualityDrafts = [];

    private void AddRename(List<Control> rows, CloudAccount account, CancellationToken token)
    {
        if (workspace.LoginSession is not { CanLogin: true } session || session is not ICloudAccountEdit service)
        {
            rows.Add(Row("Profile name", "", Text(account.DisplayName, ink: "Body")));
            return;
        }
        var field = Field(new TextBox { Text = account.DisplayName, MaxLength = 128 });
        AutomationProperties.SetName(field, "Profile name");
        var save = ActionButton(new Button { Content = "Rename", IsVisible = false, HorizontalAlignment = HorizontalAlignment.Right }, ActionKind.Primary);
        rows.Add(Row("Profile name", "", Stack(8, field, save)));
        // The key that credentials, routing and saved chats use, as in the terminal's advanced settings.
        if (account.Label.Length != 0)
            rows.Add(Row("Profile ID", "Internal identifier. Renaming does not change it.", Text(account.Name, ink: "Body")));
        // TextChanged is posted; a property change is seen before a following click.
        field.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) save.IsVisible = (field.Text ?? "").Trim() != account.DisplayName;
        };
        async Task Rename()
        {
            var label = (field.Text ?? "").Trim();
            if (!save.IsVisible || !inventory.IsEnabled) return;
            if (label.Length == 0) { status.Text = "Enter a profile name."; return; }
            if (!label.Equals(account.Name, StringComparison.OrdinalIgnoreCase) &&
                !label.Equals(account.DisplayName, StringComparison.OrdinalIgnoreCase) && names.Contains(label))
            {
                status.Text = "This name is already in use.";
                return;
            }
            await EditAccount(session, "Renaming account…", () => service.RenameAccountAsync(account.Name, label, token),
                result => result switch
                {
                    CloudEditResult.Saved or CloudEditResult.NotApplied => "Account renamed.",
                    CloudEditResult.Rejected => "The agent did not accept this name.",
                    CloudEditResult.Unsupported => "Update the agent to rename accounts.",
                    CloudEditResult.Changed => "The account changed on the agent. Review it before trying again.",
                    _ => "Rename not confirmed. Check the account before trying again.",
                }, token);
        }
        save.Click += async (_, _) => await Rename();
        field.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            await Rename();
        };
    }

    private void AddQuality(StackPanel detail, CloudAccount account, CancellationToken token)
    {
        if (account.Quality is not { } saved) return;
        if (workspace.LoginSession is not { CanLogin: true } session || session is not ICloudAccountEdit service)
        {
            Control Value(string label, QualityModel model) => Row(label, "",
                Text(model.Selected.Length != 0 ? model.Selected : Recommended(model), ink: "Body"));
            detail.Children.Add(Group("Model quality", Value("Premium", saved.Premium),
                Value("Standard", saved.Standard), Value("Light", saved.Light)));
            return;
        }

        var version = inventoryVersion;
        bool Current() => !token.IsCancellationRequested && workspace.LoginSession == session &&
            version == inventoryVersion && attempt == null;
        var draft = qualityDrafts.TryGetValue(account.Name, out var kept) && kept.Saved == saved ? kept.Draft : saved;
        IReadOnlyList<CloudModelSummary> models = [];
        bool loading = false, loaded = false;
        var fills = new List<Action>();
        var save = ActionButton(new Button { Content = "Save models" }, ActionKind.Primary);
        void Update(CloudQuality next)
        {
            draft = next;
            save.IsVisible = !draft.SameChoices(saved);
            if (save.IsVisible) qualityDrafts[account.Name] = (saved, draft);
            else qualityDrafts.Remove(account.Name);
        }

        Control Picker(string label, Func<QualityModel> get, Action<QualityModel> set)
        {
            var box = Choice(new ComboBox());
            AutomationProperties.SetName(box, label + " model");
            var custom = Field(new TextBox { PlaceholderText = "Exact model ID", IsVisible = false });
            AutomationProperties.SetName(custom, label + " model ID");
            var values = new List<string?>(); // Null is the custom entry.
            var filling = false;
            void Fill()
            {
                filling = true;
                var chosen = get().Selected;
                var items = new List<ComboBoxItem>();
                values.Clear();
                void Add(string? value, string text, bool enabled = true)
                {
                    values.Add(value);
                    items.Add(new ComboBoxItem { Content = text, IsEnabled = enabled });
                }
                Add("", Recommended(get()));
                foreach (var model in models)
                {
                    var problem = ModelProblem(model, account.Provider);
                    Add(model.Id, model.DisplayName + (problem.Length != 0 ? "  ·  " + problem : ""), problem.Length == 0);
                }
                if (!values.Contains(chosen)) Add(chosen, chosen + (loaded ? "  ·  not in catalog" : ""));
                Add(null, "Custom model ID…");
                box.ItemsSource = items;
                box.SelectedIndex = custom.IsVisible ? items.Count - 1 : values.IndexOf(chosen);
                filling = false;
            }
            box.SelectionChanged += (_, _) =>
            {
                if (filling || box.SelectedIndex < 0) return;
                var value = values[box.SelectedIndex];
                custom.IsVisible = value == null;
                if (value == null) { custom.Text = get().Selected; custom.Focus(); }
                else set(get() with { Selected = value });
            };
            custom.PropertyChanged += (_, e) =>
            {
                if (e.Property == TextBox.TextProperty && custom.IsVisible) set(get() with { Selected = (custom.Text ?? "").Trim() });
            };
            box.DropDownOpened += async (_, _) => await LoadModels();
            fills.Add(Fill);
            Fill();
            return Row(label, "", Stack(8, box, custom));
        }

        // The catalog is a provider request, so it runs only when a picker is first opened.
        async Task LoadModels()
        {
            if (loading || loaded || !Current() || session is not ICloudModelCatalogSession catalog) return;
            loading = true;
            status.Text = "Loading available models…";
            var result = new CloudModelCatalogResult([], true);
            try { result = await catalog.ModelsAsync(account.Name, token); }
            catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or IOException or Grpc.Core.RpcException) { }
            loading = false;
            if (!Current()) return;
            status.Text = result.Failed ? "Could not load available models. Reopen the list to try again, or enter a model ID." : "";
            if (result.Failed) return;
            loaded = true;
            models = result.Models;
            foreach (var fill in fills) fill();
        }

        var group = Group("Model quality",
            Picker("Premium", () => draft.Premium, model => Update(draft with { Premium = model })),
            Picker("Standard", () => draft.Standard, model => Update(draft with { Standard = model })),
            Picker("Light", () => draft.Light, model => Update(draft with { Light = model })));
        save.HorizontalAlignment = HorizontalAlignment.Right;
        save.Click += async (_, _) =>
        {
            if (!Current() || !inventory.IsEnabled) return;
            await EditAccount(session, "Saving models…", () => service.SaveQualityAsync(account.Name, saved, draft, token),
                result =>
                {
                    if (result is CloudEditResult.Saved or CloudEditResult.NotApplied) qualityDrafts.Remove(account.Name);
                    return result switch
                    {
                        CloudEditResult.Saved => "Models saved.",
                        CloudEditResult.NotApplied => "Models saved, but the agent could not apply them.",
                        CloudEditResult.Rejected => "The agent did not accept these models.",
                        CloudEditResult.Changed => "The account changed on the agent. Review its models before saving.",
                        _ => "Save not confirmed. Check the models before trying again.",
                    };
                }, token);
        };
        Update(draft);
        detail.Children.Add(Stack(10, group, save));
    }

    // Runs one agent edit with the page locked, then reloads what the agent has saved.
    private async Task EditAccount(ICloudLoginSession session, string progress, Func<Task<CloudEditResult>> edit,
        Func<CloudEditResult, string> describe, CancellationToken token)
    {
        var version = inventoryVersion;
        bool Current() => !token.IsCancellationRequested && workspace.LoginSession == session &&
            version == inventoryVersion && attempt == null;
        if (!Current()) return;
        ClearReview();
        inventory.IsEnabled = chat.IsEnabled = claude.IsEnabled = false;
        status.Text = progress;
        var result = CloudEditResult.Unconfirmed;
        try { result = await edit(); }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or IOException or Grpc.Core.RpcException) { }
        if (!Current()) return;
        status.Text = describe(result);
        await LoadInventory(token);
        if (!token.IsCancellationRequested && session == workspace.LoginSession)
            inventory.IsEnabled = chat.IsEnabled = claude.IsEnabled = session.CanLogin;
    }

    private static string Recommended(QualityModel model) =>
        model.Recommended.Length != 0 ? $"Recommended  ·  {model.Recommended}" : "Recommended";

    // The terminal's rules for a chat model (cloud_catalog_picker.go pickerEntries).
    private static string ModelProblem(CloudModelSummary model, string provider)
    {
        if (DateTimeOffset.TryParse(model.RetirementAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var retired) &&
            retired <= DateTimeOffset.UtcNow) return "retired";
        if (model.Chat == CloudModelCapability.Unsupported || model.Tools == CloudModelCapability.Unsupported ||
            provider == "mistral" && (model.Chat != CloudModelCapability.Supported || model.Tools != CloudModelCapability.Supported))
            return "needs chat and tools";
        return "";
    }
}
