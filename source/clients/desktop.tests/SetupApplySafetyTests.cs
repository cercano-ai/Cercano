using Wire = global::Agent;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class SetupApplySafetyTests : IDisposable
{
    private const string Tier = "llama_server.everyday";
    private readonly Session session = new();
    private readonly SetupWizardStore store = new(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".yaml"));
    private readonly SetupWizardState state = new()
    {
        CloudProfile = "a", Preference = "balanced", SecondaryProfile = "b", Step = SetupWizardState.StepDone
    };

    public SetupApplySafetyTests()
    {
        foreach (var name in new[] { "a", "b", "c", "d" })
            session.Profiles.Profiles.Add(new Wire.CloudProfileInfo { Name = name, Flavor = "messages", HasKey = true });
    }

    public void Dispose() => store.Clear();

    private Task<SetupWizardFlow> StartAsync()
    {
        store.Save(state);
        return SetupWizardFlow.StartAsync(session, store, default);
    }

    private async Task AssertBlockedAsync(SetupWizardFlow flow)
    {
        Assert.False(await flow.ApplyAsync(default));
        Assert.Null(session.Sent);
        Assert.Null(session.Saved);
        Assert.Empty(session.Patches);
        Assert.Empty(session.Downloads);
        Assert.True(store.Exists);
    }

    [Fact]
    public async Task RoutingTimeoutBeforeApplyKeepsProgressWithoutWrites()
    {
        var flow = await StartAsync();
        session.FailRouting = true;
        await AssertBlockedAsync(flow);
    }

    [Fact]
    public async Task MissingAssignmentsAreNotTreatedAsEmptyRouting()
    {
        var flow = await StartAsync();
        session.Providers.Assignments = null;
        await AssertBlockedAsync(flow);
    }

    [Fact]
    public async Task FailedRefreshInvalidatesPreviouslyReviewedRouting()
    {
        var flow = await StartAsync();
        session.FailRouting = true;
        await flow.DiscoverAsync(default);
        session.FailRouting = false;
        await AssertBlockedAsync(flow);
    }

    [Fact]
    public async Task ConcurrentTaskOverrideIsNotOverwritten()
    {
        var flow = await StartAsync();
        session.Providers.Assignments.Tasks["chat"] = new() { Quality = "premium" };
        await AssertBlockedAsync(flow);
    }

    [Fact]
    public async Task BackupsExcludePrimaryDuplicatesMissingAndExcludedProfiles()
    {
        var routes = session.Providers.Assignments;
        routes.PrimaryBackups.AddRange(new[] { "c", "a", "c", "gone", "d" });
        routes.SecondaryBackup = "c";
        state.ExcludedProfiles.Add("d");
        var flow = await StartAsync();
        Assert.True(await flow.ApplyAsync(default));
        var sent = Assert.IsType<Wire.RoutingAssignments>(session.Sent);
        Assert.Equal("c", Assert.Single(sent.PrimaryBackups));
        Assert.Equal("c", sent.PrimaryBackup);
        Assert.Equal("c", Assert.Single(sent.SecondaryBackups));
        Assert.Equal("c", sent.SecondaryBackup);
    }

    private Task<SetupWizardFlow> StartResumedCloudEditAsync()
    {
        session.Profiles.Profiles[0].ModelChoices = new() { ImageModel = "image", TierOverrides = { ["standard"] = "custom" } };
        state.TierPicks["most_capable.cloud"] = "new";
        state.CloudPicksEdited["most_capable.cloud"] = true;
        return StartAsync();
    }

    [Fact]
    public async Task ResumedCloudEditPreservesOtherModelChoices()
    {
        session.Scenario = "success";
        var flow = await StartResumedCloudEditAsync();
        Assert.True(await flow.ApplyAsync(default), flow.Status);
        var saved = Assert.IsType<Wire.CloudProfileInfo>(session.Saved);
        Assert.Equal("edit", Assert.Single(session.Calls));
        Assert.Equal("a", saved.Name);
        Assert.Equal("messages", saved.Flavor);
        var choices = saved.ModelChoices;
        Assert.Equal("image", choices.ImageModel);
        Assert.Equal("custom", choices.TierOverrides["standard"]);
        Assert.Equal("new", choices.TierOverrides["premium"]);
    }

    [Theory]
    [InlineData("disabled", true)]
    [InlineData("pinned", true)]
    [InlineData("success", false)]
    public async Task ResumedCloudEditRequiresPermissionAndLiveKey(string scenario, bool hasKey)
    {
        session.Profiles.Active = "b"; // Applying would otherwise activate the selected account.
        var flow = await StartResumedCloudEditAsync();
        session.Scenario = scenario;
        session.Profiles.Profiles[0].HasKey = hasKey;

        await AssertBlockedAsync(flow);
        Assert.Equal("Cloud model choices require a connected account and permission to edit it.", flow.Status);
        Assert.Empty(session.Calls);
        var progress = Assert.IsType<SetupWizardState>(store.Load());
        Assert.Equal("new", progress.TierPicks["most_capable.cloud"]);
        Assert.True(progress.CloudPicksEdited["most_capable.cloud"]);
    }

    [Fact]
    public async Task BalancedTemplateRoutesTasksAcrossAllDestinations()
    {
        var flow = await StartAsync();
        Assert.True(await flow.ApplyAsync(default));
        var tasks = Assert.IsType<Wire.RoutingAssignments>(session.Sent).Tasks;
        Assert.Equal("primary", tasks["chat"].Destination);
        Assert.Equal("secondary", tasks["reconnaissance"].Destination);
        Assert.Equal("local", tasks["watchdog"].Destination);
    }

    [Fact]
    public async Task CloudOnlyIgnoresLeftoverLocalPicks()
    {
        session.Catalog.RecommendedOpenModels["everyday"] = "recommended";
        state.TierPicks[Tier] = "leftover";
        var flow = await StartAsync();
        Assert.True(await flow.ApplyAsync(default));
        Assert.Empty(session.Patches);
        Assert.Empty(session.Downloads);
        Assert.Empty(flow.RequiredDownloads());
    }

    private Task<SetupWizardFlow> StartLocalAsync()
    {
        state.UseLocal = true;
        session.Catalog.RecommendedOpenModels["everyday"] = "recommended";
        session.Config.ModelTiers[Tier] = "current";
        return StartAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentLocalTierWinsOverCatalogOrResumedRecommendation(bool resumedPick)
    {
        if (resumedPick) state.TierPicks[Tier] = "recommended";
        var flow = await StartLocalAsync();
        Assert.True(await flow.ApplyAsync(default));
        Assert.DoesNotContain(session.Patches, patch => patch.ModelTierKey == Tier);
        Assert.Empty(session.Downloads);
        Assert.Empty(flow.RequiredDownloads());
    }

    [Fact]
    public async Task ExplicitLocalReplacementSurvivesRestart()
    {
        var flow = await StartLocalAsync();
        flow.PickOpenModel("everyday", "replacement");
        var resumed = await SetupWizardFlow.StartAsync(session, store, default);
        Assert.True(await resumed.ApplyAsync(default));
        Assert.Contains(session.Patches, p => p.ModelTierKey == Tier && p.ModelTierValue == "replacement");
    }

    private const string Secret = "synthetic-key-value";

    [Theory]
    [InlineData("disabled", "")]
    [InlineData("pinned", "")]
    [InlineData("cancelled", "")]
    [InlineData("blank", "")]
    [InlineData("unknown", "")]
    [InlineData("existing", "")]
    [InlineData("conflict", "create")]
    [InlineData("ambiguous", "create")]
    [InlineData("key", "create,key")]
    [InlineData("activate", "create,key,activate")]
    [InlineData("success", "create,key,activate")]
    public async Task ApiKeyConnectionStopsAtFirstUnconfirmedWrite(string scenario, string expected)
    {
        session.Scenario = scenario;
        session.Providers.Providers.Add(new Wire.CloudProvider { Id = "subscription", Flavor = "messages", Route = "subscription" });
        session.Providers.Providers.Add(new Wire.CloudProvider { Id = "chat", Flavor = "responses" });
        session.Providers.Providers.Add(new Wire.CloudProvider { Id = "future", Flavor = "messages", Tier = "coming_soon" });
        session.Providers.Providers.Add(new Wire.CloudProvider
        {
            Id = "preset", Flavor = "chat_completions", Backend = "sample", BaseUrl = "https://example.invalid/v1"
        });
        if (scenario == "existing") session.Profiles.Profiles.Add(new Wire.CloudProfileInfo { Name = "PRESET" });
        var flow = await SetupWizardFlow.StartAsync(session, store, default);
        Assert.Equal("preset", Assert.Single(flow.KeyProviders).Id);
        var success = await flow.ConnectKeyAsync(scenario == "unknown" ? "other" : "preset",
            scenario == "blank" ? "  " : Secret, new CancellationToken(scenario == "cancelled"));
        Assert.Equal(expected, string.Join(',', session.Calls));
        Assert.Equal(scenario == "success", success);
        Assert.DoesNotContain(Secret, flow.Status);
        Assert.Equal(success, store.Exists);
        if (!success) return;
        Assert.Equal(new Wire.CloudProfileInfo
        {
            Name = "preset", Flavor = "chat_completions", Backend = "sample", BaseUrl = "https://example.invalid/v1"
        }, session.Saved);
        Assert.Equal("preset", store.Load()?.CloudProfile);
        Assert.Equal("api_key", store.Load()?.AuthMethod);
        Assert.DoesNotContain(Secret, File.ReadAllText(store.Path));
        Assert.False(await flow.ConnectKeyAsync("preset", Secret, default));
        Assert.Equal(expected, string.Join(',', session.Calls));
    }

    private sealed class Session : ISetupWizardSession
    {
        public readonly Wire.GetCloudProfilesResponse Profiles = new() { Active = "a" };
        public readonly Wire.GetCloudProvidersResponse Providers = new() { Assignments = new() { Primary = "a", Secondary = "b" } };
        public readonly Wire.GetConfigResponse Config = new() { OpenRuntime = "llama_server" };
        public readonly Wire.ListRuntimeModelsResponse Catalog = new();
        public readonly List<Wire.UpdateConfigRequest> Patches = new();
        public readonly List<string> Downloads = new();
        public Wire.RoutingAssignments? Sent;
        public Wire.CloudProfileInfo? Saved;
        public bool FailRouting;

        public string Scenario = "disabled";
        public readonly List<string> Calls = [];
        public bool IsPinned => Scenario == "pinned";
        public bool CanLogin => Scenario != "disabled";
        public Task<Wire.GetCloudProvidersResponse> ReadCloudProvidersAsync(CancellationToken t) => FailRouting ? throw new TimeoutException() : Task.FromResult(Providers.Clone());
        public Task<Wire.GetCloudProfilesResponse> ReadCloudProfilesAsync(CancellationToken t) => Task.FromResult(Profiles.Clone());
        public Task<Wire.GetConfigResponse> ReadConfigAsync(CancellationToken t) => Task.FromResult(Config.Clone());
        public Task<Wire.ListRuntimeModelsResponse> ReadRuntimeCatalogAsync(CancellationToken t) => Task.FromResult(Catalog.Clone());
        public Task<Wire.UpdateRoutingAssignmentsResponse> UpdateRoutingAsync(Wire.RoutingAssignments value, CancellationToken t) { Sent = value.Clone(); return Task.FromResult(new Wire.UpdateRoutingAssignmentsResponse { Ok = true }); }
        public Task<Wire.UpsertCloudProfileResponse> SaveCloudProfileAsync(Wire.CloudProfileInfo value, bool createOnly, CancellationToken t)
        {
            Saved = value.Clone();
            Calls.Add(createOnly ? "create" : "edit");
            return Task.FromResult(new Wire.UpsertCloudProfileResponse
            {
                Ok = Scenario != "conflict", Error = Scenario == "ambiguous" ? Secret : ""
            });
        }
        public Task<Wire.UpdateConfigResponse> UpdateConfigAsync(Wire.UpdateConfigRequest value, CancellationToken t) { Patches.Add(value.Clone()); return Task.FromResult(new Wire.UpdateConfigResponse { Success = true }); }
        public Task<bool> EnrollDownloadAsync(string runtime, string id, CancellationToken t) { Downloads.Add(id); return Task.FromResult(true); }
        public Task<bool> ActivateCloudProfileAsync(string name, CancellationToken t)
        {
            Calls.Add("activate");
            if (Scenario == "activate") return Task.FromResult(false);
            Profiles.Active = name;
            return Task.FromResult(true);
        }
        public Task<bool> SetProfileKeyAsync(string name, string key, CancellationToken t)
        {
            Calls.Add("key");
            if (Scenario == "key") throw new InvalidOperationException(key);
            Profiles.Profiles.Add(new Wire.CloudProfileInfo { Name = name, HasKey = key == Secret });
            return Task.FromResult(key == Secret);
        }
        public Task<bool> RuntimeReadyAsync(string runtime, CancellationToken t) => throw new NotSupportedException();
        public IAsyncEnumerable<LoginStep> LoginAsync(bool claude, string profile, bool active, CancellationToken t) => throw new NotSupportedException();
        public Task<bool> SubmitLoginCodeAsync(string login, string code, CancellationToken t) => throw new NotSupportedException();
    }
}
