using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class OllamaAddressTests
{
    private const string DefaultUrl = "http://localhost:11434";
    private const string NewUrl = "http://ollama.example:11434";
    private const string CredentialUrl = "http://fixture-user:fixture-secret@localhost:11434";

    [Theory]
    [InlineData("http://localhost:11434", true)]
    [InlineData("https://agent.example", true)]
    [InlineData("http://[::1]:11434", true)]
    [InlineData("http://server/path", false)]
    [InlineData("https://server?key=example", false)]
    [InlineData("http://server#token", false)]
    [InlineData("http://server:0", false)]
    [InlineData("http://server:65536", false)]
    [InlineData("http://user%40server", false)]
    [InlineData("file://server", false)]
    public void PlainOriginsOnly(string input, bool accepted) => Assert.Equal(accepted, RuntimeSettings.IsPlainAddress(input));

    [AvaloniaFact]
    public async Task ConfirmationIsSingleUseAndBoundToReviewAndPage()
    {
        using var agent = new Fixture();
        var (page, window) = await OpenAsync(agent);
        try
        {
            using var lifetime = new CancellationTokenSource();
            await page.RefreshAsync(lifetime.Token);
            window.UpdateLayout();
            Assert.Equal(DefaultUrl, AddressBox(page).Text);

            var canceled = Review(page, NewUrl);
            Assert.Contains(VisibleText(page), text => text.Contains(agent.Address));
            Assert.Contains(VisibleText(page), text => text.Contains(NewUrl));
            Assert.Empty(agent.Patches);
            Click(FindButton(page, "Cancel"));
            Assert.Null(VisibleButton(page, "Confirm address"));
            Assert.Empty(agent.Patches);

            var expired = Review(page, NewUrl);
            Click(canceled);
            Assert.Empty(agent.Patches);
            Assert.Same(expired, FindButton(page, "Confirm address"));
            lifetime.Cancel();
            Click(expired);
            Assert.Empty(agent.Patches);

            await page.RefreshAsync(CancellationToken.None);
            var confirm = Review(page, NewUrl);
            Click(confirm);
            Click(confirm);

            Assert.Equal(new Agent.UpdateConfigRequest { OllamaUrl = NewUrl }, Assert.Single(agent.Patches));
            Assert.NotEmpty(agent.Readbacks);
            Assert.All(agent.Readbacks, url => Assert.Equal(NewUrl, url));
            Assert.Equal(NewUrl, AddressBox(page).Text);
            Assert.Null(VisibleButton(page, "Confirm address"));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task CredentialAddressCannotBeConfirmed()
    {
        using var agent = new Fixture();
        var (page, window) = await OpenAsync(agent);
        try
        {
            await page.RefreshAsync(CancellationToken.None);
            EditAddress(page, CredentialUrl);
            if (VisibleButton(page, "Review address") is { } review) Click(review);
            Assert.Null(VisibleButton(page, "Confirm address"));
            Assert.Empty(agent.Patches);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task SavedCredentialAddressIsNeverDisplayed()
    {
        using var agent = new Fixture { OllamaUrl = CredentialUrl };
        var (page, window) = await OpenAsync(agent);
        try
        {
            await page.RefreshAsync(CancellationToken.None);
            window.UpdateLayout();
            Assert.DoesNotContain("fixture-user", AddressBox(page).Text ?? "");
            Assert.DoesNotContain("fixture-secret", AddressBox(page).Text ?? "");
            Assert.DoesNotContain(VisibleText(page), text =>
                text.Contains("fixture-user") || text.Contains("fixture-secret"));
            Assert.Empty(agent.Patches);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task PinnedOwnerSavesAddressButCannotSwitchRuntime()
    {
        using var agent = new Fixture { IsPinned = true };
        var (page, window) = await OpenAsync(agent);
        try
        {
            await page.RefreshAsync(CancellationToken.None);
            window.UpdateLayout();
            var runtime = page.GetVisualDescendants().OfType<ComboBox>().Single(box => Equals(box.SelectedItem, "ollama"));
            Assert.False(runtime.IsEffectivelyEnabled);
            Assert.False(FindButton(page, "Save runtime").IsEffectivelyEnabled);
            Click(Review(page, NewUrl));
            Assert.Equal(new Agent.UpdateConfigRequest { OllamaUrl = NewUrl }, Assert.Single(agent.Patches));
            Assert.NotEmpty(agent.Readbacks);
            Assert.False(runtime.IsEffectivelyEnabled); // a save must not unlock restart-only settings
            Assert.True(AddressBox(page).IsEffectivelyEnabled);
        }
        finally { window.Close(); }
    }

    private static async Task<(RuntimeSettings Page, Window Window)> OpenAsync(Fixture agent)
    {
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, agent.Address, CancellationToken.None);
        var page = new RuntimeSettings(model);
        var window = new Window { Content = page };
        window.Show();
        return (page, window);
    }

    private static TextBox AddressBox(RuntimeSettings page) =>
        page.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "OllamaAddress");

    private static void EditAddress(RuntimeSettings page, string url)
    {
        AddressBox(page).Text = url;
        Dispatcher.UIThread.RunJobs();
    }

    private static Button Review(RuntimeSettings page, string url)
    {
        EditAddress(page, url);
        var review = FindButton(page, "Review address");
        Assert.True(review.IsEffectivelyEnabled);
        Click(review);
        return FindButton(page, "Confirm address");
    }

    private static Button? VisibleButton(RuntimeSettings page, string label) =>
        page.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => b.IsEffectivelyVisible && Equals(b.Content, label));

    private static Button FindButton(RuntimeSettings page, string label) =>
        Assert.IsType<Button>(VisibleButton(page, label));

    private static IEnumerable<string> VisibleText(RuntimeSettings page) =>
        page.GetVisualDescendants().OfType<TextBlock>().Where(b => b.IsEffectivelyVisible).Select(b => b.Text ?? "");

    private static void Click(Button button) => button.RaiseEvent(new(Button.ClickEvent));

    private sealed class Fixture : IAgentSession, IGeneralConfigSession, IOllamaEndpoint
    {
        public string Address => "fixture:123";
        public bool IsPinned { get; init; }
        public string OllamaUrl { get; set; } = DefaultUrl;
        public List<Agent.UpdateConfigRequest> Patches { get; } = [];
        public List<string> Readbacks { get; } = [];

        public Task<Agent.GetConfigResponse> ReadGeneralConfigAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Patches.Count > 0) Readbacks.Add(OllamaUrl);
            return Task.FromResult(new Agent.GetConfigResponse { OpenRuntime = "ollama", OllamaUrl = OllamaUrl, EditPermissions = new() { AllFields = true } });
        }

        public Task<Agent.UpdateConfigResponse> UpdateGeneralConfigAsync(Agent.UpdateConfigRequest patch, CancellationToken token)
        {
            Patches.Add(patch.Clone());
            OllamaUrl = patch.OllamaUrl;
            return Task.FromResult(new Agent.UpdateConfigResponse { Success = true });
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
