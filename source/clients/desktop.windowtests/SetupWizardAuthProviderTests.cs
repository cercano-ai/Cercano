using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using System.Runtime.CompilerServices;
using Wire = global::Agent;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class SetupWizardAuthProviderTests
{
    [AvaloniaFact]
    public async Task ManualCodeIsOfferedExplicitlyAndClearedBeforeSubmission()
    {
        using var app = await Fixture.OpenAsync();
        Click(app.Window, "Add account (Claude sign-in)");
        var field = Input(app.Window, "Sign-in code");
        Assert.NotEqual('\0', field.PasswordChar);
        Assert.False(field.IsUndoEnabled);
        field.Text = "fixture-code";
        Assert.Equal(0, app.Agent.Submissions);
        app.Agent.OnSubmit = () => Assert.Empty(field.Text ?? "");
        Click(app.Window, "Submit code");
        Assert.Equal(1, app.Agent.Submissions);
        Assert.True(field.IsEnabled); // fake rejects; retry remains available
        Assert.DoesNotContain("fixture-code", File.Exists(app.Path) ? File.ReadAllText(app.Path) : "");
        field.Text = "unsubmitted";
        Click(app.Window, "Cancel sign-in");
        Assert.True(app.Agent.LoginToken.IsCancellationRequested);
        Assert.Empty(field.Text ?? "");
    }

    [AvaloniaFact]
    public async Task AcceptedManualCodeSelectsOnlyTheConfirmedAccount()
    {
        using var app = await Fixture.OpenAsync();
        app.Agent.AcceptCode = true;
        Click(app.Window, "Add account (Claude sign-in)");
        var field = Input(app.Window, "Sign-in code");
        field.Text = "fixture-code";
        Click(app.Window, "Submit code");
        Assert.Equal(1, app.Agent.Submissions);
        Assert.Empty(field.Text ?? "");
        Assert.DoesNotContain(Controls<TextBox>(app.Window), c => c.PlaceholderText == "Sign-in code");
        var progress = File.ReadAllText(app.Path);
        Assert.Contains("cercano-claude", progress);
        Assert.DoesNotContain("fixture-code", progress);
        Assert.DoesNotContain("fixture-login", progress);
        Assert.DoesNotContain("fixture=manual", progress);
    }

    [AvaloniaFact]
    public async Task ManualCodeRequiresAnOfferAndLoginPermission()
    {
        using var app = await Fixture.OpenAsync();
        app.Agent.ManualUrl = "https://example.invalid/oauth/authorize";
        Click(app.Window, "Add account (Claude sign-in)");
        Assert.DoesNotContain(Controls<TextBox>(app.Window), c => c.PlaceholderText == "Sign-in code");
        Assert.DoesNotContain(Controls<SelectableTextBlock>(app.Window), c => c.Text?.Contains("example.invalid") == true);
        app.Window.Close();
        using var pinned = await Fixture.OpenAsync(pinned: true);
        Assert.False(ButtonFor(pinned.Window, "Add account (Claude sign-in)").IsEnabled);
        Assert.DoesNotContain(Controls<ComboBox>(pinned.Window), c => c.PlaceholderText == "Choose API key provider");
    }

    [AvaloniaFact]
    public async Task CustomEndpointUsesCreateOnlyAndQualityChangesWaitForApply()
    {
        using var app = await Fixture.OpenAsync();
        var picker = Controls<ComboBox>(app.Window).Single(c => c.PlaceholderText == "Choose API key provider");
        picker.SelectedItem = "Custom endpoint";
        Input(app.Window, "Custom account name").Text = "fixture-custom";
        var endpoint = Input(app.Window, "Base URL (HTTP or HTTPS)");
        endpoint.Text = "https://user:password@example.invalid/v1";
        Input(app.Window, "API key").Text = "fixture-key";
        Assert.False(ButtonFor(app.Window, "Connect").IsEnabled);
        Assert.Empty(app.Agent.AccountWrites);
        endpoint.Text = "https://example.invalid/v1";
        Click(app.Window, "Connect");
        Assert.Equal(new[] { "create", "key", "activate" }, app.Agent.AccountWrites);
        Assert.Equal("https://example.invalid/v1", app.Agent.Profile!.BaseUrl);
        Assert.Equal("chat_completions", app.Agent.Profile.Flavor);
        Assert.DoesNotContain("fixture-key", File.ReadAllText(app.Path));
        Assert.DoesNotContain("example.invalid", File.ReadAllText(app.Path));

        Click(app.Window, "Edit provider quality models");
        Input(app.Window, "economy").Text = "fixture-economy";
        Input(app.Window, "premium").Text = "";
        Click(app.Window, "Next");
        Click(app.Window, "Cloud processing");
        Assert.Contains(Controls<TextBlock>(app.Window), t => t.Text?.Contains("inherit provider default") == true);
        Assert.NotNull(app.Agent.Profile.ModelChoices);
        Assert.Equal("original-premium", app.Agent.Profile.ModelChoices.TierOverrides["premium"]);
        Assert.DoesNotContain("update", app.Agent.AccountWrites);
        Click(app.Window, "Apply setup");
        Assert.Contains("update", app.Agent.AccountWrites);
        Assert.Equal("fixture-economy", app.Agent.Profile.ModelChoices.TierOverrides["economy"]);
        Assert.False(app.Agent.Profile.ModelChoices.TierOverrides.ContainsKey("premium"));
        Assert.Equal("original-image", app.Agent.Profile.ModelChoices.ImageModel);
    }

    [AvaloniaTheory]
    [InlineData(true, true, true)]   // pinned
    [InlineData(true, false, false)] // no login permission
    [InlineData(false, true, false)] // key removed after review
    public async Task ReviewedQualityEditRequiresLiveKeyAndPermission(bool hasKey, bool canLogin, bool pinned)
    {
        using var app = await Fixture.OpenAsync();
        app.Agent.Profile = new Wire.CloudProfileInfo { Name = "fixture-custom", Flavor = "chat_completions", HasKey = true };
        var flow = new SetupWizardFlow(app.Agent, new SetupWizardStore(app.Path), new SetupWizardState(), resumed: true);
        await flow.DiscoverAsync(CancellationToken.None);
        flow.SelectExistingAccount("fixture-custom");
        flow.PickCloudModel("most_capable", "fixture-premium");
        app.Agent.Profile.HasKey = hasKey;
        app.Agent.CanLogin = canLogin;
        app.Agent.IsPinned = pinned;

        Assert.False(await flow.ApplyAsync(CancellationToken.None));
        Assert.Contains("require a connected account", flow.Status);
        Assert.Empty(app.Agent.AccountWrites);
    }

    [AvaloniaFact]
    public async Task RejectedCustomCreationNeverSendsKey()
    {
        using var app = await Fixture.OpenAsync();
        app.Agent.RejectCreate = true;
        Controls<ComboBox>(app.Window).Single().SelectedItem = "Custom endpoint";
        Input(app.Window, "Custom account name").Text = "fixture-custom";
        Input(app.Window, "Base URL (HTTP or HTTPS)").Text = "https://example.invalid/v1";
        var key = Input(app.Window, "API key");
        key.Text = "fixture-key";
        Click(app.Window, "Connect");
        Assert.Equal(new[] { "create" }, app.Agent.AccountWrites);
        Assert.Empty(key.Text ?? "");
        Assert.DoesNotContain(Controls<TextBlock>(app.Window), t => t.Text?.Contains("fixture-key") == true);
    }

    private static IEnumerable<T> Controls<T>(Window window) => window.GetLogicalDescendants().OfType<T>();
    private static TextBox Input(Window window, string label) => Controls<TextBox>(window).Single(x => x.PlaceholderText == label);
    private static Button ButtonFor(Window window, string label) => Controls<Button>(window).Single(x => Equals(x.Content, label));
    private static void Click(Window window, string label)
    {
        var button = ButtonFor(window, label);
        Assert.True(button.IsEffectivelyEnabled, label);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class Fixture : IDisposable
    {
        public readonly string Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"setup-auth-{Guid.NewGuid():N}.yaml");
        public readonly Session Agent = new();
        public SetupWizardWindow Window = null!;

        public static async Task<Fixture> OpenAsync(bool pinned = false)
        {
            var self = new Fixture();
            self.Agent.IsPinned = pinned;
            var flow = new SetupWizardFlow(self.Agent, new SetupWizardStore(self.Path), new SetupWizardState(), resumed: false);
            await flow.DiscoverAsync(CancellationToken.None);
            self.Window = new SetupWizardWindow(self.Agent, flow);
            self.Window.Show();
            return self;
        }

        public void Dispose()
        {
            if (Window.IsVisible) Window.Close();
            File.Delete(Path);
        }
    }

    private sealed class Session : ISetupWizardSession
    {
        public bool IsPinned { get; set; }
        public bool CanLogin { get; set; } = true;
        public string ManualUrl = "https://claude.ai/oauth/authorize?fixture=manual";
        public CancellationToken LoginToken;
        public int Submissions;
        public bool AcceptCode;
        private readonly TaskCompletionSource<bool> submitted = new();
        public Action? OnSubmit;
        public bool RejectCreate;
        public Wire.CloudProfileInfo? Profile;
        public List<string> AccountWrites = [];
        private readonly Wire.RoutingAssignments routing = new();

        public async IAsyncEnumerable<LoginStep> LoginAsync(bool claude, string profile, bool setActive,
            [EnumeratorCancellation] CancellationToken token)
        {
            LoginToken = token;
            yield return new LoginStep("https://claude.ai/oauth/authorize", ManualUrl, "", "fixture-login", false, false);
            await submitted.Task.WaitAsync(token);
            Profile = new Wire.CloudProfileInfo { Name = profile, HasKey = true };
            routing.Primary = profile;
            yield return new LoginStep("", "", "", "", true, true);
        }

        public Task<bool> SubmitLoginCodeAsync(string loginId, string code, CancellationToken token)
        {
            Assert.Equal("fixture-login", loginId);
            Assert.Equal("fixture-code", code);
            Assert.Equal(LoginToken, token);
            OnSubmit?.Invoke();
            Submissions++;
            if (AcceptCode) submitted.TrySetResult(true);
            return Task.FromResult(AcceptCode);
        }

        public Task<Wire.GetCloudProvidersResponse> ReadCloudProvidersAsync(CancellationToken token) =>
            Task.FromResult(new Wire.GetCloudProvidersResponse { Assignments = routing.Clone(), Active = routing.Primary });
        public Task<Wire.GetCloudProfilesResponse> ReadCloudProfilesAsync(CancellationToken token)
        {
            var result = new Wire.GetCloudProfilesResponse { Active = routing.Primary };
            if (Profile != null) result.Profiles.Add(Profile.Clone());
            return Task.FromResult(result);
        }
        public Task<Wire.GetConfigResponse> ReadConfigAsync(CancellationToken token) => Task.FromResult(new Wire.GetConfigResponse());
        public Task<Wire.ListRuntimeModelsResponse> ReadRuntimeCatalogAsync(CancellationToken token) => Task.FromResult(new Wire.ListRuntimeModelsResponse());
        public Task<Wire.UpsertCloudProfileResponse> SaveCloudProfileAsync(Wire.CloudProfileInfo profile, bool createOnly, CancellationToken token)
        {
            AccountWrites.Add(createOnly ? "create" : "update");
            if (createOnly && RejectCreate) return Task.FromResult(new Wire.UpsertCloudProfileResponse { Error = "fixture-key" });
            var hadKey = Profile?.HasKey == true;
            Profile = profile.Clone();
            Profile.HasKey = hadKey;
            if (createOnly)
                Profile.ModelChoices = new Wire.ProfileModelChoices { ImageModel = "original-image", TierOverrides = { ["premium"] = "original-premium" } };
            return Task.FromResult(new Wire.UpsertCloudProfileResponse { Ok = true });
        }
        public Task<bool> SetProfileKeyAsync(string name, string key, CancellationToken token)
        {
            AccountWrites.Add("key");
            Assert.Equal(Profile!.Name, name);
            Assert.Equal("fixture-key", key);
            Profile.HasKey = true;
            return Task.FromResult(true);
        }
        public Task<bool> ActivateCloudProfileAsync(string name, CancellationToken token)
        {
            AccountWrites.Add("activate");
            routing.Primary = name;
            return Task.FromResult(true);
        }
        public Task<Wire.UpdateRoutingAssignmentsResponse> UpdateRoutingAsync(Wire.RoutingAssignments assignments, CancellationToken token) =>
            Task.FromResult(new Wire.UpdateRoutingAssignmentsResponse { Ok = true });
        public Task<Wire.UpdateConfigResponse> UpdateConfigAsync(Wire.UpdateConfigRequest patch, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> EnrollDownloadAsync(string runtime, string modelId, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> RuntimeReadyAsync(string runtime, CancellationToken token) => throw new NotSupportedException();
    }
}
