using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Wire = global::Agent;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// The main window resolves the wizard store through a process-wide override.
[CollectionDefinition(nameof(SetupWizardNavigationTests), DisableParallelization = true)]
public sealed class WizardStateCollection { }

[Collection(nameof(SetupWizardNavigationTests))]
public sealed class SetupWizardNavigationTests
{
    [AvaloniaFact]
    public async Task SetupReusesOwnedWindowAndOnlyExplicitApplyWrites()
    {
        using var app = new Fixture();
        var wizard = await app.OpenAsync();
        Assert.Same(app.Owner, wizard.Owner);
        Assert.False(ButtonFor(wizard, "Back").IsEnabled);
        Assert.False(ButtonFor(wizard, "Apply setup").IsVisible);
        Click(wizard, "Use fixture (active)");
        Click(wizard, "Next");
        Assert.Same(wizard, await app.OpenAsync());
        Click(wizard, "Cloud + local helpers");
        Assert.Equal("open", app.Store.Load()?.Step);
        Click(wizard, "Next");
        AssertReview(wizard);
        Click(wizard, "Back");
        Assert.Equal("preference", app.Store.Load()?.Step);
        Click(wizard, "Back");
        Assert.Equal("resources", app.Store.Load()?.Step);
        Click(wizard, "Next");
        Click(wizard, "Cloud processing");
        AssertReview(wizard);
        Assert.Empty(app.Agent.Writes);
        Click(wizard, "Apply setup");
        Assert.Equal("fixture", Assert.Single(app.Agent.Writes).Primary);
        Assert.Empty(app.Owner.OwnedWindows);
        Assert.False(app.Store.Exists);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WizardButtonsUseSharedActionStyles(bool daylight)
    {
        using var app = new Fixture();
        var wizard = await app.OpenAsync();
        wizard.RequestedThemeVariant = daylight ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
        wizard.UpdateLayout();
        ActionButtonProbe.Check(wizard, ButtonFor(wizard, "Next"), "action-primary");
        ActionButtonProbe.Check(wizard, ButtonFor(wizard, "Cancel"), "action-secondary");
        ActionButtonProbe.Check(wizard, ButtonFor(wizard, "Use fixture (active)"), "action-secondary");
        Assert.Empty(app.Agent.Writes);
    }

    // Like the theme, the app zoom reaches the wizard and follows changes while it is open, without stacking.
    [AvaloniaFact]
    public async Task WizardFollowsTheOwnerZoom()
    {
        using var app = new Fixture();
        var zoom = typeof(MainWindow).GetMethod("SetZoom", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        zoom.Invoke(app.Owner, [200]);
        var wizard = await app.OpenAsync();
        double Scale() => Avalonia.VisualExtensions.TransformToVisual(ButtonFor(wizard, "Next"), wizard)!.Value.M11;
        Assert.Equal(2, Scale(), 6);
        Assert.Equal(1040, wizard.MinWidth); // 520 at 100%.
        zoom.Invoke(app.Owner, [110]);
        wizard.UpdateLayout();
        Assert.Equal(1.1, Scale(), 6);
        Assert.Equal(572, wizard.MinWidth, 6);
        zoom.Invoke(app.Owner, [100]);
        wizard.UpdateLayout();
        Assert.Equal(1, Scale(), 6);
        Assert.Equal((520d, 420d), (wizard.MinWidth, wizard.MinHeight));
        Click(wizard, "Use fixture (active)");
        Click(wizard, "Next");
        Assert.Empty(app.Agent.Writes);
    }

    // The wizard is not modal, so the theme can change while it is open.
    [AvaloniaFact]
    public async Task WizardFollowsTheOwnerTheme()
    {
        using var app = new Fixture();
        Palette.Apply(app.Owner, "synthwave");
        var wizard = await app.OpenAsync();
        DialogThemeTests.AssertPalette(app.Owner, wizard, "synthwave");
        foreach (var theme in Palette.Names)
        {
            Palette.Apply(app.Owner, theme);
            wizard.UpdateLayout();
            DialogThemeTests.AssertPalette(app.Owner, wizard, theme);
            ActionButtonProbe.Check(wizard, ButtonFor(wizard, "Next"), "action-primary");
            ActionButtonProbe.Check(wizard, ButtonFor(wizard, "Cancel"), "action-secondary");
        }
    }

    [AvaloniaFact]
    public async Task LocalTierPickersFilterModelsAndResumeBeforeApplying()
    {
        using var app = new Fixture();
        app.Agent.Config.OpenRuntime = "llama_server";
        app.Agent.Config.ModelTiers.Add("llama_server.everyday", "existing-unlisted-model");
        app.Agent.Config.ModelTiers.Add("llama_server.vision", "untouched-vision");
        app.Agent.Catalog.Models.AddRange([
            new() { Id = "chat", DisplayName = "Local chat", Runtime = "llama_server", DownloadState = "downloaded", SupportsChat = true },
            new() { Id = "embed", DisplayName = "Local embed", Runtime = "llama_server", Source = "catalog", SupportsEmbed = true },
            new() { Id = "remote", DisplayName = "Hosted chat", Runtime = "other", Source = "catalog", SupportsChat = true },
        ]);
        app.Agent.Catalog.RecommendedOpenModels.Add("everyday", "chat");
        var wizard = await app.OpenAsync();
        Click(wizard, "Use fixture (active)");
        Click(wizard, "Next");
        Click(wizard, "Cloud + local helpers");

        Assert.Equal(5, wizard.GetLogicalDescendants().OfType<ComboBox>().Count());
        Assert.Equal("existing-unlisted-model", Picker(wizard, "everyday").SelectedItem);
        foreach (var tier in new[] { "most_capable", "fast_light", "fast_light_text" })
        {
            var picker = Picker(wizard, tier);
            Assert.DoesNotContain("Hosted chat", picker.Items.Cast<string>());
            Assert.DoesNotContain("Local embed", picker.Items.Cast<string>());
            picker.SelectedItem = "Local chat";
        }
        var embedding = Picker(wizard, "embedding");
        Assert.DoesNotContain("Local chat", embedding.Items.Cast<string>());
        embedding.SelectedItem = "Local embed";
        Assert.Empty(app.Agent.ConfigWrites);
        Assert.Empty(app.Agent.Downloads);
        Assert.Empty(app.Agent.Writes);

        wizard.Close();
        wizard = await app.OpenAsync();
        Assert.Equal("Local embed", Picker(wizard, "embedding").SelectedItem);
        Assert.Equal("Local chat", Picker(wizard, "fast_light_text").SelectedItem);
        Click(wizard, "Next");
        AssertText(wizard, "Embeddings: Local embed");
        AssertText(wizard, "Everyday development: existing-unlisted-model");
        AssertText(wizard, "Downloads after confirmation: Local embed");
        Assert.Empty(app.Agent.ConfigWrites);
        Assert.Empty(app.Agent.Downloads);
        Assert.Empty(app.Agent.Writes);
        Click(wizard, "Apply setup");
        Assert.Equal(new[] { "llama_server.most_capable", "llama_server.fast_light", "llama_server.fast_light_text", "llama_server.embedding" },
            app.Agent.ConfigWrites.Select(p => p.ModelTierKey));
        Assert.Equal("Local embed", app.Agent.ConfigWrites.Last().ModelTierValue);
        Assert.Equal("embed", Assert.Single(app.Agent.Downloads));
    }

    [AvaloniaFact]
    public async Task ConfiguredEmbeddingOutsideTierMapWinsOverRecommendation()
    {
        using var app = new Fixture();
        app.Agent.Config.OpenRuntime = "llama_server";
        app.Agent.Config.EmbeddingModel = "existing-embedding";
        app.Agent.Catalog.Models.Add(new Wire.RuntimeModel { Id = "embed", Runtime = "llama_server", Source = "catalog", SupportsEmbed = true });
        app.Agent.Catalog.RecommendedOpenModels.Add("embedding", "embed");
        var wizard = await app.OpenAsync();
        Click(wizard, "Use fixture (active)");
        Click(wizard, "Next");
        Click(wizard, "Cloud + local helpers");
        Assert.Equal("existing-embedding", Picker(wizard, "embedding").SelectedItem);
        Click(wizard, "Next");
        AssertText(wizard, "Embeddings: existing-embedding");
        Assert.Empty(app.Agent.Writes);
        Assert.Empty(app.Agent.ConfigWrites);
        Assert.Empty(app.Agent.Downloads);
        Click(wizard, "Apply setup");
        Assert.Single(app.Agent.Writes);
        Assert.Empty(app.Agent.ConfigWrites);
        Assert.Empty(app.Agent.Downloads);
    }

    [AvaloniaFact]
    public async Task BalancedSuggestsHostedSecondaryForFrontierAndKeepsExplicitNone()
    {
        using var app = new Fixture();
        app.Agent.AddProfile("hosted", "deepinfra", hasKey: true);
        app.Agent.AddProfile("frontier", "openai", hasKey: true);
        var wizard = await app.OpenAsync();
        Click(wizard, "Use frontier");
        Click(wizard, "Next");
        var secondary = Picker(wizard, "secondary");
        Assert.Equal("fixture", secondary.SelectedItem); // Prefer the active hosted account.
        secondary.SelectedIndex = 0;
        Click(wizard, "Cloud + local helpers");
        Click(wizard, "Back");
        Assert.Equal("None (use primary)", Picker(wizard, "secondary").SelectedItem);
        Assert.Empty(app.Agent.AccountCalls);
        Assert.Empty(app.Agent.Writes);
    }

    [AvaloniaFact]
    public async Task BalancedSecondaryUsesASeparateConnectedHostedAccountAfterApply()
    {
        using var app = new Fixture();
        app.Agent.AddProfile("hosted", "deepinfra", hasKey: true);
        app.Agent.AddProfile("no-key", "deepinfra", hasKey: false);
        app.Agent.AddProfile("frontier", "openai", hasKey: true);
        var wizard = await app.OpenAsync();
        Click(wizard, "Use fixture (active)");
        Click(wizard, "Next");
        var secondary = Picker(wizard, "secondary");
        Assert.Equal(new[] { "None (use primary)", "hosted" }, secondary.Items.Cast<string>());
        secondary.SelectedItem = "hosted";
        Click(wizard, "Cloud + local helpers");
        Assert.Equal("hosted", app.Store.Load()?.SecondaryProfile);
        Click(wizard, "Back");
        Assert.Equal("hosted", Picker(wizard, "secondary").SelectedItem);
        Click(wizard, "Cloud + local helpers");
        Click(wizard, "Next");
        wizard.Close();
        wizard = await app.OpenAsync();
        AssertReview(wizard);
        AssertText(wizard, "Secondary cloud account: hosted");
        Assert.Empty(app.Agent.AccountCalls);
        Assert.Empty(app.Agent.ConfigWrites);
        Assert.Empty(app.Agent.Writes);
        Click(wizard, "Apply setup");
        var routing = Assert.Single(app.Agent.Writes);
        Assert.Equal("fixture", routing.Primary);
        Assert.Equal("hosted", routing.Secondary);
        Assert.Equal("secondary", routing.Tasks["dispatch"].Destination);
        Assert.Equal("local", routing.Tasks["compaction"].Destination);
        Assert.Empty(app.Agent.AccountCalls);
    }

    private static ComboBox Picker(Window wizard, string tier) =>
        Assert.Single(wizard.GetLogicalDescendants().OfType<ComboBox>().Where(p => Equals(p.Tag, tier)));

    [AvaloniaFact]
    public async Task RepeatedSetupWhileDiscoveringOpensOnlyOneWizard()
    {
        using var app = new Fixture();
        var discovery = app.Agent.DelayDiscovery();
        await app.SendSetupAsync();
        await app.SendSetupAsync();
        Assert.Empty(app.Owner.OwnedWindows);

        await FinishDiscoveryAsync(discovery);

        var wizard = Assert.IsType<SetupWizardWindow>(Assert.Single(app.Owner.OwnedWindows));
        Assert.Equal(1, app.Agent.DiscoveryReads);
        Assert.Same(wizard, await app.OpenAsync());
        wizard.Close();
        Assert.NotSame(wizard, await app.OpenAsync());
        Assert.Equal(2, app.Agent.DiscoveryReads);
        Assert.Empty(app.Agent.Writes);
    }

    [AvaloniaFact]
    public async Task PendingDiscoveryDoesNotBlockAnotherOwner()
    {
        using var first = new Fixture();
        var discovery = first.Agent.DelayDiscovery();
        await first.SendSetupAsync();

        using var second = new Fixture();
        var secondWizard = await second.OpenAsync();
        Assert.Same(second.Owner, secondWizard.Owner);
        Assert.Empty(first.Owner.OwnedWindows);

        await FinishDiscoveryAsync(discovery);

        var firstWizard = Assert.IsType<SetupWizardWindow>(Assert.Single(first.Owner.OwnedWindows));
        Assert.Same(first.Owner, firstWizard.Owner);
        Assert.Same(secondWizard, Assert.Single(second.Owner.OwnedWindows));
        Assert.Empty(first.Agent.Writes);
        Assert.Empty(second.Agent.Writes);
    }

    [AvaloniaFact]
    public async Task DiscoveryFailureAllowsRetry()
    {
        using var app = new Fixture();
        var discovery = app.Agent.DelayDiscovery();
        await app.SendSetupAsync();

        await FinishDiscoveryAsync(discovery, cancel: true);

        Assert.Empty(app.Owner.OwnedWindows);
        Assert.Contains("Could not open the setup wizard", app.Model.Status);
        app.Agent.ResumeDiscovery();
        Assert.Same(app.Owner, (await app.OpenAsync()).Owner);
        Assert.Equal(2, app.Agent.DiscoveryReads);
    }

    [AvaloniaFact]
    public async Task ClosingOwnerCancelsPendingDiscoveryAndIgnoresItsResult()
    {
        using var app = new Fixture();
        var discovery = app.Agent.DelayDiscovery();
        await app.SendSetupAsync();
        var status = app.Model.Status;

        app.Owner.Close();
        Assert.True(app.Agent.DiscoveryToken.IsCancellationRequested);
        // The fake still completes successfully, even though cancellation was requested.
        await FinishDiscoveryAsync(discovery);

        Assert.Empty(app.Owner.OwnedWindows);
        Assert.Equal(status, app.Model.Status);
    }

    [AvaloniaFact]
    public async Task DiscoveryResultIsDiscardedWhenSessionChanges()
    {
        using var app = new Fixture();
        var discovery = app.Agent.DelayDiscovery();
        await app.SendSetupAsync();
        using var replacement = new Session();
        await app.Model.LoadAsync(replacement, "replacement", default);

        await FinishDiscoveryAsync(discovery);

        Assert.Empty(app.Owner.OwnedWindows);
        Assert.Same(app.Owner, (await app.OpenAsync()).Owner);
        Assert.Equal(1, app.Agent.DiscoveryReads);
        Assert.Equal(1, replacement.DiscoveryReads);
    }

    private static async Task FinishDiscoveryAsync(TaskCompletionSource<Wire.ListRuntimeModelsResponse> discovery, bool cancel = false)
    {
        // Complete off the UI thread so the flow's context-free awaits can
        // finish before we drain the window continuation on the dispatcher.
        await Task.Run(() =>
        {
            if (cancel) discovery.SetCanceled();
            else discovery.SetResult(new Wire.ListRuntimeModelsResponse());
        });
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    [AvaloniaFact]
    public async Task CloseResumesReviewButCancelDiscardsIt()
    {
        using var app = new Fixture();
        var wizard = await app.ReviewAsync();
        wizard.Close();
        Assert.Equal("done", app.Store.Load()?.Step);
        var resumed = await app.OpenAsync();
        Assert.NotSame(wizard, resumed);
        AssertText(resumed, "resuming (done)");
        AssertReview(resumed);
        Click(resumed, "Cancel");
        Assert.Empty(app.Owner.OwnedWindows);
        Assert.False(app.Store.Exists);
        AssertText(await app.OpenAsync(), "Setup — resources");
        Assert.Empty(app.Agent.Writes);
    }

    [AvaloniaTheory]
    [InlineData(true, "Could not verify setup")]
    [InlineData(false, "Routing update not confirmed")]
    public async Task ApplyErrorsPreserveReviewAndAllowRetry(bool timeout, string message)
    {
        using var app = new Fixture();
        var wizard = await app.ReviewAsync();
        app.Agent.Timeout = timeout;
        app.Agent.Accept = false;
        Click(wizard, "Apply setup");
        AssertText(wizard, message);
        AssertReview(wizard);
        Assert.Equal("done", app.Store.Load()?.Step);
        Assert.Equal(timeout ? 0 : 1, app.Agent.Writes.Count);
        Assert.True(ButtonFor(wizard, "Cancel").IsEnabled);
        app.Agent.Timeout = false;
        app.Agent.Accept = true;
        Click(wizard, "Apply setup");
        Assert.Equal(timeout ? 1 : 2, app.Agent.Writes.Count);
        Assert.Empty(app.Owner.OwnedWindows);
        Assert.False(app.Store.Exists);
    }

    private const string TestKey = "synthetic-window-value";

    [AvaloniaFact]
    public async Task ApiKeyOnlySentOnExplicitConnect()
    {
        using var app = new Fixture();
        app.Agent.CanLogin = true;
        var wizard = await app.OpenAsync();
        T Find<T>() where T : Control => wizard.GetLogicalDescendants().OfType<T>().Single();
        var picker = Find<ComboBox>();
        var field = Find<TextBox>();
        Assert.False(ButtonFor(wizard, "Connect").IsEnabled);
        Assert.Equal('•', field.PasswordChar);
        Assert.False(field.IsUndoEnabled);
        picker.SelectedIndex = 0;
        field.Text = "  ";
        Assert.False(ButtonFor(wizard, "Connect").IsEnabled);
        field.Text = TestKey;
        picker.SelectedIndex = 1;
        Assert.True(string.IsNullOrEmpty(field.Text));
        field.Text = TestKey;
        Assert.Empty(app.Agent.AccountCalls);
        Assert.False(app.Store.Exists);
        Click(wizard, "Connect");
        Assert.True(string.IsNullOrEmpty(field.Text));
        Assert.Equal(new[] { "create:two", "key:two", "activate:two" }, app.Agent.AccountCalls);
        AssertText(wizard, "account activated");
        Assert.True(ButtonFor(wizard, "Use two (active)").IsVisible);
        Assert.Equal("two", app.Store.Load()?.CloudProfile);
        Assert.DoesNotContain(TestKey, File.ReadAllText(app.Store.Path));
        Find<ComboBox>().SelectedIndex = 0;
        var unused = Find<TextBox>();
        unused.Text = TestKey;
        Click(wizard, "Next");
        Assert.True(string.IsNullOrEmpty(unused.Text));
        Assert.Equal(3, app.Agent.AccountCalls.Count);
        Assert.Empty(app.Agent.Writes);
    }

    [AvaloniaFact]
    public async Task ApiKeyUnavailableWithoutLoginPermission()
    {
        using var app = new Fixture();
        var wizard = await app.OpenAsync();
        Assert.Empty(wizard.GetLogicalDescendants().OfType<TextBox>());
    }

    private static void AssertReview(Window wizard)
    {
        AssertText(wizard, "not yet applied");
        AssertText(wizard, "Cloud account: fixture");
        Assert.False(ButtonFor(wizard, "Next").IsVisible);
        Assert.True(ButtonFor(wizard, "Apply setup").IsVisible);
    }

    private static void AssertText(Window wizard, string text) =>
        Assert.Contains(wizard.GetLogicalDescendants().OfType<TextBlock>(),
            block => block.IsEffectivelyVisible && block.Text?.Contains(text) == true);

    private static Button ButtonFor(Window wizard, string label) =>
        wizard.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Content, label));

    private static void Click(Window wizard, string label)
    {
        var button = ButtonFor(wizard, label);
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled, label);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (wizard.IsVisible) wizard.UpdateLayout();
    }

    private sealed class Fixture : IDisposable
    {
        private const string Variable = "CERCANO_WIZARD_STATE";
        private readonly string? previous = Environment.GetEnvironmentVariable(Variable);
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("wizard-navigation-");
        public readonly WorkspaceViewModel Model = new();
        public readonly MainWindow Owner = new();
        public readonly Session Agent = new();
        public readonly SetupWizardStore Store;

        public Fixture()
        {
            var path = Path.Combine(root.FullName, "wizard_state.yaml");
            Store = new SetupWizardStore(path);
            Environment.SetEnvironmentVariable(Variable, path);
        }

        public async Task SendSetupAsync()
        {
            if (!Owner.IsVisible)
            {
                await Model.LoadAsync(Agent, "fixture", default);
                await Model.HistoryLoaded;
                Owner.DataContext = Model;
                Owner.Show();
            }
            var count = Model.Transcript.Count;
            Model.Draft = "/setup";
            await Model.Send();
            Assert.Empty(Model.Draft);
            Assert.Equal(count, Model.Transcript.Count);
            Assert.Equal(0, Agent.Sends);
        }

        public async Task<SetupWizardWindow> OpenAsync()
        {
            await SendSetupAsync();
            var wizard = Assert.IsType<SetupWizardWindow>(Assert.Single(Owner.OwnedWindows));
            wizard.UpdateLayout();
            return wizard;
        }

        public async Task<SetupWizardWindow> ReviewAsync()
        {
            var wizard = await OpenAsync();
            Click(wizard, "Use fixture (active)");
            Click(wizard, "Next");
            Click(wizard, "Cloud processing");
            AssertReview(wizard);
            Assert.Empty(Agent.Writes);
            return wizard;
        }

        public void Dispose()
        {
            try { Owner.Close(); }
            finally
            {
                Environment.SetEnvironmentVariable(Variable, previous);
                Agent.Dispose();
                root.Delete(true);
            }
        }
    }

    private sealed class Session : IAgentSession, ITurnSession, ICloudLoginSession, ISetupWizardSession
    {
        public bool Timeout;
        public bool Accept = true;
        public int Sends;
        public readonly List<Wire.RoutingAssignments> Writes = [];
        public bool IsPinned => false;
        public bool CanLogin { get; set; }
        public readonly List<string> AccountCalls = [];
        private readonly Wire.GetCloudProfilesResponse profiles = new()
        {
            Active = "fixture", Profiles = { new Wire.CloudProfileInfo { Name = "fixture", HasKey = true } }
        };
        public string Address => "fixture";
        public string? PinnedConversation => "mine";
        public void Dispose() { }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken t) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("mine", "Own", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken t) => AsyncEnumerable.Empty<HistoryPage>();
        public IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text, CancellationToken t)
        {
            Sends++;
            throw new NotSupportedException();
        }

        public Task<Wire.GetCloudProvidersResponse> ReadCloudProvidersAsync(CancellationToken t) =>
            Timeout ? throw new TimeoutException() : Task.FromResult(new Wire.GetCloudProvidersResponse
            {
                Assignments = new() { Primary = "fixture" },
                Providers = {
                    new Wire.CloudProvider { Id = "one", Label = "First", Flavor = "messages" },
                    new Wire.CloudProvider { Id = "two", Label = "Second", Flavor = "chat_completions" }
                }
            });
        public Task<Wire.GetCloudProfilesResponse> ReadCloudProfilesAsync(CancellationToken t) =>
            Task.FromResult(profiles.Clone());
        public readonly Wire.GetConfigResponse Config = new();
        public readonly Wire.ListRuntimeModelsResponse Catalog = new();
        public readonly List<Wire.UpdateConfigRequest> ConfigWrites = [];
        public readonly List<string> Downloads = [];
        public void AddProfile(string name, string provider, bool hasKey) =>
            profiles.Profiles.Add(new Wire.CloudProfileInfo { Name = name, Provider = provider, HasKey = hasKey });
        public Task<Wire.GetConfigResponse> ReadConfigAsync(CancellationToken t) => Task.FromResult(Config.Clone());
        private TaskCompletionSource<Wire.ListRuntimeModelsResponse>? discovery;
        public int DiscoveryReads { get; private set; }
        public CancellationToken DiscoveryToken { get; private set; }
        public TaskCompletionSource<Wire.ListRuntimeModelsResponse> DelayDiscovery() => discovery = new();
        public void ResumeDiscovery() => discovery = null;
        public Task<Wire.ListRuntimeModelsResponse> ReadRuntimeCatalogAsync(CancellationToken t)
        {
            DiscoveryReads++;
            DiscoveryToken = t;
            return discovery?.Task ?? Task.FromResult(Catalog.Clone());
        }
        public Task<Wire.UpdateRoutingAssignmentsResponse> UpdateRoutingAsync(Wire.RoutingAssignments value, CancellationToken t)
        {
            Writes.Add(value.Clone());
            return Task.FromResult(new Wire.UpdateRoutingAssignmentsResponse { Ok = Accept });
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken t) => throw new NotSupportedException();
        public Task<bool> SubmitCodeAsync(string id, string code, CancellationToken t) => throw new NotSupportedException();
        public Task<Wire.UpsertCloudProfileResponse> SaveCloudProfileAsync(Wire.CloudProfileInfo profile, bool createOnly, CancellationToken t)
        {
            AccountCalls.Add((createOnly ? "create:" : "edit:") + profile.Name);
            return Task.FromResult(new Wire.UpsertCloudProfileResponse { Ok = createOnly });
        }
        public Task<Wire.UpdateConfigResponse> UpdateConfigAsync(Wire.UpdateConfigRequest patch, CancellationToken t)
        {
            ConfigWrites.Add(patch.Clone());
            return Task.FromResult(new Wire.UpdateConfigResponse { Success = true });
        }
        public Task<bool> EnrollDownloadAsync(string runtime, string id, CancellationToken t)
        {
            Downloads.Add(id);
            return Task.FromResult(true);
        }
        public Task<bool> ActivateCloudProfileAsync(string name, CancellationToken t)
        {
            AccountCalls.Add("activate:" + name);
            profiles.Active = name;
            return Task.FromResult(true);
        }
        public Task<bool> SetProfileKeyAsync(string name, string key, CancellationToken t)
        {
            AccountCalls.Add("key:" + name);
            profiles.Profiles.Add(new Wire.CloudProfileInfo { Name = name, HasKey = key == TestKey });
            return Task.FromResult(key == TestKey);
        }
        public Task<bool> RuntimeReadyAsync(string runtime, CancellationToken t) => throw new NotSupportedException();
        public IAsyncEnumerable<LoginStep> LoginAsync(bool claude, string profile, bool active, CancellationToken t) => throw new NotSupportedException();
        public Task<bool> SubmitLoginCodeAsync(string login, string code, CancellationToken t) => throw new NotSupportedException();
    }
}
