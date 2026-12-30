using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class CloudAccountEditTests
{
    private static readonly CloudQuality Saved = new(new("", "large"), new("medium", "medium"), new("legacy", "small"));

    [AvaloniaFact]
    public async Task RenameShowsTheNewNameAndKeepsTheProfileKey()
    {
        using var fixture = new Fixture();
        await fixture.OpenAsync();
        var name = fixture.Box("Profile name");
        Assert.Equal("work", name.Text);
        Assert.False(fixture.Button("Rename").IsVisible);

        name.Text = "OTHER"; // the other account's name
        fixture.Click("Rename");
        Assert.Empty(fixture.Renames);
        Assert.Contains("This name is already in use.", fixture.Texts);
        name.Text = "  ";
        fixture.Click("Rename");
        Assert.Empty(fixture.Renames);

        name.Text = "Client A";
        fixture.Click("Rename");
        Assert.Equal(("work", "Client A"), Assert.Single(fixture.Renames));
        Assert.Contains("Account renamed.", fixture.Texts);
        Assert.Contains("Client A  ·  openai  ·  Active", fixture.Texts);
        Assert.Contains("work", fixture.Texts); // Profile ID
        Assert.Equal("Client A", fixture.Box("Profile name").Text);
        fixture.Click("Remove account");
        Assert.Contains(fixture.Texts, text => text?.StartsWith("Remove Client A from") == true);
    }

    [AvaloniaTheory]
    [InlineData(CloudEditResult.Unsupported, "Update the agent to rename accounts.")]
    [InlineData(CloudEditResult.Rejected, "The agent did not accept this name.")]
    [InlineData(CloudEditResult.Unconfirmed, "Rename not confirmed. Check the account before trying again.")]
    public async Task RenameFailureKeepsTheOldNameAndUnlocksThePage(CloudEditResult result, string message)
    {
        using var fixture = new Fixture { Result = result };
        await fixture.OpenAsync();
        fixture.Box("Profile name").Text = "Client A";
        fixture.Click("Rename");
        Assert.Contains(message, fixture.Texts);
        Assert.Equal("work", fixture.Box("Profile name").Text);
        Assert.True(fixture.Box("Profile name").IsEffectivelyEnabled);
    }

    [AvaloniaFact]
    public async Task QualityPickersLoadTheCatalogOnceAndSaveTheDraft()
    {
        using var fixture = new Fixture();
        await fixture.OpenAsync();
        var premium = fixture.Picker("Premium model");
        Assert.Equal("Recommended  ·  large", Selected(premium));
        Assert.Equal("medium", Selected(fixture.Picker("Standard model")));
        Assert.Equal("legacy", Selected(fixture.Picker("Light model")));
        Assert.Empty(fixture.CatalogRequests);
        Assert.False(fixture.Button("Save models").IsVisible);

        await fixture.LoadCatalogAsync(premium);
        await fixture.LoadCatalogAsync(fixture.Picker("Standard model"));
        Assert.Equal("work", Assert.Single(fixture.CatalogRequests));
        Assert.Equal("Recommended  ·  large", Selected(premium));
        Assert.Equal("legacy  ·  not in catalog", Selected(fixture.Picker("Light model")));
        Assert.False(Items(premium).Single(item => item.Content!.ToString()!.StartsWith("Old")).IsEnabled);
        Assert.False(Items(premium).Single(item => item.Content!.ToString()!.StartsWith("Chatless")).IsEnabled);

        Select(premium, "Medium");
        var custom = fixture.Box("Light model ID");
        Assert.False(custom.IsVisible);
        Select(fixture.Picker("Light model"), "Custom model ID…");
        Assert.True(custom.IsVisible);
        Assert.Equal("legacy", custom.Text);
        custom.Text = " exact-id ";
        Select(fixture.Picker("Standard model"), "Recommended  ·  medium");
        fixture.Click("Save models");

        var (name, expected, draft) = Assert.Single(fixture.Saves);
        Assert.Equal("work", name);
        Assert.Equal(Saved, expected);
        Assert.Equal(("medium", "", "exact-id"), (draft.Premium.Selected, draft.Standard.Selected, draft.Light.Selected));
        Assert.Contains("Models saved.", fixture.Texts);
        Assert.Equal("exact-id", Selected(fixture.Picker("Light model")));
        Assert.False(fixture.Button("Save models").IsVisible);
    }

    [AvaloniaFact]
    public async Task UnconfirmedSaveAndOtherActionsKeepTheDraft()
    {
        using var fixture = new Fixture { Result = CloudEditResult.Unconfirmed };
        await fixture.OpenAsync();
        await fixture.LoadCatalogAsync(fixture.Picker("Premium model"));
        Select(fixture.Picker("Premium model"), "Medium");
        fixture.Click("Save models");
        Assert.Contains("Save not confirmed. Check the models before trying again.", fixture.Texts);
        Assert.Equal("medium", Selected(fixture.Picker("Premium model")));
        Assert.True(fixture.Button("Save models").IsVisible);

        fixture.Result = CloudEditResult.Saved;
        fixture.Box("Profile name").Text = "Client A";
        fixture.Click("Rename"); // reloads the page
        Assert.Equal("medium", Selected(fixture.Picker("Premium model")));

        // A change made by another client discards the draft instead of overwriting that change.
        fixture.Quality = Saved with { Standard = new("new", "medium") };
        fixture.Box("Profile name").Text = "Client B";
        fixture.Click("Rename");
        Assert.Equal("Recommended  ·  large", Selected(fixture.Picker("Premium model")));
        Assert.Equal("new", Selected(fixture.Picker("Standard model")));
    }

    [AvaloniaFact]
    public async Task CatalogFailureAllowsRetryAndCustomIds()
    {
        using var fixture = new Fixture { CatalogFails = true };
        await fixture.OpenAsync();
        var premium = fixture.Picker("Premium model");
        await fixture.LoadCatalogAsync(premium);
        Assert.Contains(fixture.Texts, text => text?.StartsWith("Could not load available models. Reopen") == true);
        Select(premium, "Custom model ID…");
        fixture.Box("Premium model ID").Text = "exact-id";
        fixture.CatalogFails = false;
        await fixture.LoadCatalogAsync(premium);
        Assert.Equal(2, fixture.CatalogRequests.Count);
        Assert.Equal("exact-id", fixture.Box("Premium model ID").Text);
        Assert.Equal("Custom model ID…", Selected(premium));
        fixture.Click("Save models");
        Assert.Equal("exact-id", Assert.Single(fixture.Saves).Draft.Premium.Selected);
    }

    private static IEnumerable<ComboBoxItem> Items(ComboBox box) => box.ItemsSource!.Cast<ComboBoxItem>();
    private static string? Selected(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Content?.ToString();
    private static void Select(ComboBox box, string text) =>
        box.SelectedItem = Items(box).Single(item => Equals(item.Content, text));

    private sealed class Fixture : IAgentSession, ICloudLoginSession, ICloudInventory, ICloudRemoval, ICloudModelCatalogSession, ICloudAccountEdit
    {
        private readonly WorkspaceViewModel workspace = new();
        private readonly CloudAccounts page;
        private readonly Window window;
        private string label = "";
        public CloudQuality Quality = Saved;
        public CloudEditResult Result = CloudEditResult.Saved;
        public bool CatalogFails;
        public List<(string Name, string Label)> Renames { get; } = [];
        public List<(string Name, CloudQuality Expected, CloudQuality Draft)> Saves { get; } = [];
        public List<string> CatalogRequests { get; } = [];

        public Fixture()
        {
            page = new CloudAccounts(workspace);
            window = new Window { Content = new ScrollViewer { Content = page }, Width = 1000, Height = 900 };
            window.Show();
        }

        public async Task OpenAsync()
        {
            await workspace.LoadAsync(this, Address, default);
            await page.RefreshAsync(default);
            window.UpdateLayout();
        }

        // Only the selected account's controls are shown.
        private IEnumerable<T> Shown<T>() where T : Control => page.GetVisualDescendants().OfType<T>()
            .Where(control => control.GetVisualAncestors().OfType<StackPanel>().All(panel => panel.IsVisible));
        public Button Button(string text) => Shown<Button>().Single(button => Equals(button.Content, text));
        public TextBox Box(string name) => Shown<TextBox>().Single(box => AutomationProperties.GetName(box) == name);
        public ComboBox Picker(string name) => Shown<ComboBox>().Single(box => AutomationProperties.GetName(box) == name);
        public string?[] Texts => Shown<TextBlock>().Select(text => text.Text).ToArray();
        public void Click(string text)
        {
            Button(text).RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        public async Task LoadCatalogAsync(ComboBox box)
        {
            box.IsDropDownOpen = true;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            box.IsDropDownOpen = false;
        }

        public string Address => "fixture:123";
        public bool CanLogin => true;
        public Task<IReadOnlyList<CloudAccount>> AccountsAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<CloudAccount>>(
            [new("work", "openai", true, true, label, Quality), new("other", "anthropic", false, true, "", Saved)]);
        public Task<CloudEditResult> RenameAccountAsync(string name, string value, CancellationToken token)
        {
            Renames.Add((name, value));
            if (Result == CloudEditResult.Saved) label = value;
            return Task.FromResult(Result);
        }
        public Task<CloudEditResult> SaveQualityAsync(string name, CloudQuality expected, CloudQuality draft, CancellationToken token)
        {
            Saves.Add((name, expected, draft));
            if (Result == CloudEditResult.Saved) Quality = draft;
            return Task.FromResult(Result);
        }
        public Task<CloudModelCatalogResult> ModelsAsync(string profile, CancellationToken token)
        {
            CatalogRequests.Add(profile);
            static CloudModelSummary Model(string id, string name, CloudModelCapability chat, string retired = "") =>
                new(id, name, 0, chat, CloudModelCapability.Supported, CloudModelCapability.Unknown, CloudModelCapability.Unknown,
                    [], false, retired, "", null, null);
            return Task.FromResult(CatalogFails ? new CloudModelCatalogResult([], true) : new CloudModelCatalogResult(
            [
                Model("medium", "Medium", CloudModelCapability.Supported),
                Model("old", "Old", CloudModelCapability.Supported, "2020-01-01T00:00:00Z"),
                Model("chatless", "Chatless", CloudModelCapability.Unsupported),
            ], false));
        }
        public Task<bool> RemoveAccountAsync(string name, CancellationToken token) => throw new NotSupportedException();
        public IAsyncEnumerable<LoginStep> LoginAsync(bool claude, string profile, bool setActive, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> SubmitCodeAsync(string id, string code, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() => window.Close();
    }
}
