using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wire = global::Agent;

namespace Cercano.Desktop;

/// <summary>
/// Headless setup wizard flow, mirroring the CLI wizard
/// (source/clients/cli/internal/ui/wizard_page.go and
/// source/server/pkg/setupstate/state.go): real resource discovery through
/// the agent, preference selection, existing-account reuse or sign-in, local
/// open-model picks, an accurate review, and an explicit apply. All writes go
/// through ISetupWizardSession (the agent); progress persists to the shared
/// wizard_state.yaml so an interrupted run resumes in either client, and no
/// credential ever lands in progress state or status text.
/// </summary>
internal sealed class SetupWizardFlow
{
    private readonly ISetupWizardSession session;
    private readonly SetupWizardStore store;

    public SetupWizardState State { get; private set; }
    public bool Resumed { get; private set; }
    public string Status { get; set; } = "";

    // Discovered resources (read-only agent snapshots).
    public IReadOnlyList<Wire.CloudProfileInfo> Profiles { get; private set; } = Array.Empty<Wire.CloudProfileInfo>();
    public IReadOnlyList<Wire.CloudProvider> KeyProviders { get; private set; } = [];
    public bool CanConnectKey => session.CanLogin && !session.IsPinned && profilesLoaded;
    public string ActiveProfile { get; private set; } = "";
    public Wire.RoutingAssignments? CurrentRouting { get; private set; }
    public Wire.ListRuntimeModelsResponse? Catalog { get; private set; }
    public bool CatalogOk { get; private set; }

    public static readonly string[] OpenTierOrder = ["most_capable", "everyday", "fast_light", "fast_light_text", "embedding"];
    public static readonly string[] CloudTierOrder = ["most_capable", "everyday", "fast_light", "fast_light_text"];

    public SetupWizardFlow(ISetupWizardSession session, SetupWizardStore store, SetupWizardState state, bool resumed)
    {
        this.session = session;
        this.store = store;
        State = state;
        Resumed = resumed;
    }

    private Wire.GetConfigResponse? config;
    private bool profilesLoaded;

    private async Task<Wire.RoutingAssignments?> ReadRoutingAsync(CancellationToken token)
    {
        var providers = await session.ReadCloudProvidersAsync(token).ConfigureAwait(false);
        KeyProviders = providers.Providers
            .Where(p => p.Tier != "coming_soon" && p.Route.Length == 0 &&
                p.Flavor is "messages" or "chat_completions" && !string.IsNullOrWhiteSpace(p.Id) &&
                p.Id is not ("anthropic-subscription" or "openai-responses"))
            .DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        var assignments = providers.Assignments?.Clone();
        if (assignments is null) return null;
        if (assignments.Primary.Length == 0) assignments.Primary = providers.Active;
        if (assignments.PrimaryBackups.Count == 0 && assignments.PrimaryBackup.Length == 0)
            assignments.PrimaryBackup = providers.Backup;
        return assignments;
    }

    /// <summary>Never treat a failed refresh as an empty configuration.</summary>
    public async Task DiscoverAsync(CancellationToken token)
    {
        CurrentRouting = null;
        KeyProviders = [];
        profilesLoaded = false;
        config = null;
        try
        {
            var profiles = await session.ReadCloudProfilesAsync(token).ConfigureAwait(false);
            Profiles = profiles.Profiles;
            ActiveProfile = profiles.Active;
            profilesLoaded = true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Grpc.Core.RpcException or TimeoutException)
        {
            Status = "Could not load cloud accounts.";
        }
        try
        {
            CurrentRouting = await ReadRoutingAsync(token).ConfigureAwait(false);
            if (CurrentRouting is null) Status = "Could not load routing.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or Grpc.Core.RpcException or TimeoutException)
        {
            Status = "Could not load routing.";
        }
        try
        {
            config = await session.ReadConfigAsync(token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Grpc.Core.RpcException or TimeoutException)
        {
            Status = "Could not load local model settings.";
        }
        try
        {
            Catalog = await session.ReadRuntimeCatalogAsync(token).ConfigureAwait(false);
            CatalogOk = Catalog is not null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Grpc.Core.RpcException or TimeoutException)
        {
            CatalogOk = false;
        }
        AutofillTiers();
    }

    private int connecting;

    // Only a confirmed create authorizes sending the key. Never retry a partial
    // connection as an edit: the profile may now belong to another client.
    public Task<bool> ConnectKeyAsync(string providerId, string key, CancellationToken token)
    {
        var preset = KeyProviders.FirstOrDefault(p => p.Id == providerId);
        var profile = preset is null ? null : new Wire.CloudProfileInfo
        {
            Name = preset.Id, Flavor = preset.Flavor, Backend = preset.Backend, BaseUrl = preset.BaseUrl,
        };
        return ConnectKeyAsync(profile, providerId, key, token);
    }

    public Task<bool> ConnectCustomKeyAsync(string name, string endpoint, string flavor, string backend,
        string key, CancellationToken token)
    {
        if (name.Length == 0 || name.Any(char.IsControl) || !IsCustomEndpoint(endpoint) ||
            flavor is not ("messages" or "chat_completions") ||
            backend is not ("" or "openai" or "gemini" or "groq") || (flavor == "messages" && backend != ""))
        {
            Status = "Enter an account name and an HTTP(S) endpoint without credentials, a query, or a fragment.";
            return Task.FromResult(false);
        }
        return ConnectKeyAsync(new Wire.CloudProfileInfo
        {
            Name = name, BaseUrl = endpoint, Flavor = flavor, Backend = backend,
        }, "other", key, token);
    }

    public static bool IsCustomEndpoint(string value) =>
        !value.Any(c => char.IsControl(c) || c is '?' or '#') &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsWellFormedOriginalString() &&
        uri.Scheme is "http" or "https" && uri.Host.Length > 0 && uri.UserInfo.Length == 0;

    private async Task<bool> ConnectKeyAsync(Wire.CloudProfileInfo? draft, string providerId, string key, CancellationToken token)
    {
        if (Interlocked.Exchange(ref connecting, 1) != 0) return false;
        try
        {
            Status = "Choose an available provider and enter an API key.";
            bool Allowed() => !token.IsCancellationRequested && CanConnectKey;
            if (!Allowed() || draft is null || string.IsNullOrWhiteSpace(key)) return false;
            if (Profiles.Any(p => string.Equals(p.Name, draft.Name, StringComparison.OrdinalIgnoreCase)))
            {
                Status = "This account already exists. Use it above or manage it in Settings.";
                return false;
            }

            Status = "Could not confirm account creation. Check Cloud accounts in Settings.";
            var created = await session.SaveCloudProfileAsync(draft, createOnly: true, token);
            if (!created.Ok || created.Error.Length != 0 || !Allowed()) return false;

            Status = "Account created. Key storage not confirmed. Check Cloud accounts in Settings.";
            if (!await session.SetProfileKeyAsync(draft.Name, key.Trim(), token) || !Allowed()) return false;
            Status = "Key saved. Activation not confirmed. Check Cloud accounts in Settings.";
            if (!await session.ActivateCloudProfileAsync(draft.Name, token) || !Allowed()) return false;

            Status = "Account activated. Reopen setup to refresh cloud accounts.";
            // Activation can also change routing. Review and apply must use
            // the refreshed snapshot, not the pre-connection defaults.
            await DiscoverAsync(token);
            if (!Allowed() || !Profiles.Any(p => p.Name == draft.Name && p.HasKey)) return false;
            SelectAccount(draft.Name, providerId, "api_key");
            Status = CurrentRouting is null
                ? "Account activated. Reopen setup to refresh routing."
                : "API key saved and account activated.";
            return true;
        }
        catch (Exception)
        {
            // Agent errors may echo credentials. Keep only the fixed stage message.
            return false;
        }
        finally { Interlocked.Exchange(ref connecting, 0); }
    }

    /// <summary>Local eligibility mirror of the CLI: requires a catalog, RAM
    /// floor, hardware confirmation, and per-tier fit against a single memory
    /// pool (never summed GPUs).</summary>
    public string LocalResourceBlock()
    {
        if (!CatalogOk || Catalog is null) return "Runtime catalog unavailable.";
        if (Catalog.SystemRamBytes <= 0) return "Could not confirm local memory.";
        const long ramFloor = 48L << 30;
        if (Catalog.SystemRamBytes < ramFloor) return "Local helpers need at least 48 GB of memory.";
        if (!Catalog.HardwareOk) return "Could not confirm local hardware.";
        long pool = Catalog.MemoryTopology == "unified"
            ? Catalog.UnifiedMemoryBytes
            : Catalog.Gpus.Select(g => g.GpuMemoryBytes).DefaultIfEmpty(0).Max();
        if (pool < ramFloor) return "Local helpers need at least 48 GB of usable memory.";
        return "";
    }

    public static long EstimateOverheadBytes(long weights) => (512L << 20) + weights / 20;

    public string OpenPickValue(string tier) => State.TierPicks.GetValueOrDefault(OpenTierKey(tier)) ?? "";

    public IEnumerable<Wire.RuntimeModel> OpenModelCandidates(string tier) => CatalogOk && Catalog is not null
        ? Catalog.Models.Where(m => m.Runtime == "llama_server" && m.Id.Length > 0 &&
            (m.Source == "catalog" || m.DownloadState == "downloaded") &&
            (tier == "embedding" ? m.SupportsEmbed : m.SupportsChat))
        : [];

    internal static string ModelName(Wire.RuntimeModel model) =>
        model.DisplayName.Length == 0 ? model.Id : model.DisplayName;

    public string AccountLabel(string name) =>
        Profiles.FirstOrDefault(p => p.Name == name)?.ProfileLabel is { Length: > 0 } label ? label : name;

    public IEnumerable<string> BalancedSecondaryAccounts() => profilesLoaded
        ? Profiles.Where(IsBalancedSecondaryAccount).Select(p => p.Name)
        : [];

    public string InitialBalancedSecondary(IReadOnlyList<string> accounts)
    {
        if (State.Preference == "balanced") return State.SecondaryProfile;
        if (CurrentRouting is { } routing && accounts.Contains(routing.Secondary)) return routing.Secondary;
        // Like the CLI, suggest a hosted account alongside a frontier primary.
        if (!Profiles.Any(p => p.Name == State.CloudProfile && IsFrontierAccount(p))) return "";
        return accounts.Contains(ActiveProfile) ? ActiveProfile : accounts.FirstOrDefault() ?? "";
    }

    // Match the CLI's hosted resource class, separate from the primary account.
    private bool IsBalancedSecondaryAccount(Wire.CloudProfileInfo p) =>
        p.HasKey && p.Name.Length > 0 && p.Name != State.CloudProfile &&
        !State.ExcludedProfiles.Contains(p.Name) && !IsFrontierAccount(p);

    private static bool IsFrontierAccount(Wire.CloudProfileInfo p) =>
        p.Provider is "anthropic" or "anthropic-subscription" or "openai" or "openai-responses" ||
        p.Route == "chatgpt" || (p.Flavor == "messages" && p.Route == "subscription");

    public static string OpenTierKey(string tier) => "llama_server." + tier;
    public static string CloudTierKey(string tier) => tier + ".cloud";

    private static string ConfiguredOpenPick(Wire.GetConfigResponse current, string tier)
    {
        var value = current.ModelTiers.GetValueOrDefault(OpenTierKey(tier));
        return !string.IsNullOrEmpty(value) ? value : tier == "embedding" ? current.EmbeddingModel : "";
    }

    private Wire.RuntimeModel? OpenCatalogModel(string tier, string idOrLabel) =>
        OpenModelCandidates(tier).FirstOrDefault(m => m.Id == idOrLabel || ModelName(m) == idOrLabel);

    /// <summary>Fill only empty open tier slots from the agent's recommended
    /// catalog (server-side RAM-tiered defaults); explicit picks are kept.</summary>
    public void AutofillTiers()
    {
        if (config is null) return;
        foreach (var tier in OpenTierOrder)
        {
            var key = OpenTierKey(tier);
            // Older progress also persisted automatic recommendations as picks.
            if (State.TierPicks.ContainsKey(key + ".edited")) continue;
            var current = ConfiguredOpenPick(config, tier);
            if (current.Length > 0)
                State.TierPicks[key] = current;
            else if (string.IsNullOrEmpty(State.TierPicks.GetValueOrDefault(key)) && CatalogOk &&
                Catalog!.RecommendedOpenModels.TryGetValue(tier, out var id) && id.Length > 0)
                State.TierPicks[key] = id;
        }
    }

    public void PickOpenModel(string tier, string idOrLabel)
    {
        State.TierPicks[OpenTierKey(tier)] = idOrLabel;
        State.TierPicks[OpenTierKey(tier) + ".edited"] = "true";
        Persist();
    }

    /// <summary>Selecting an existing account clears pending cloud picks, per
    /// CLI selectExistingAccount.</summary>
    public void SelectExistingAccount(string name)
    {
        if (State.CloudProfile == name) return;
        SelectAccount(name, "existing", "existing");
    }

    private void SelectAccount(string name, string provider, string method)
    {
        State.CloudProfile = name;
        State.CloudProvider = provider;
        State.AuthMethod = method;
        foreach (var tier in CloudTierOrder)
            State.TierPicks.Remove(CloudTierKey(tier));
        State.CloudPicksEdited.Clear();
        Persist();
    }

    public void PickCloudModel(string tier, string model)
    {
        var key = CloudTierKey(tier);
        State.TierPicks[key] = model;
        State.CloudPicksEdited[key] = true;
        Persist();
    }

    public void ChoosePreference(string preference, bool useLocal, string secondary)
    {
        State.Preference = preference;
        State.UseLocal = useLocal;
        State.SecondaryProfile = secondary;
        if (State.AuthMethod != "api_key")
        {
            State.CloudProvider = "existing";
            State.AuthMethod = "existing";
        }
        AutofillTiers();
        // A preference that uses local helpers passes through the open-model
        // step; cloud-only choices go straight to review.
        State.Step = useLocal ? SetupWizardState.StepOpen : SetupWizardState.StepDone;
        Persist();
    }

    public bool Next()
    {
        if (!State.Advance()) return false;
        Persist();
        return true;
    }

    /// <summary>Back from the first screen keeps progress and reports that the
    /// window should close (CLI back() semantics).</summary>
    public bool Back()
    {
        if (!State.Previous())
            return false;
        Persist();
        return true;
    }

    /// <summary>Accurate review: what is pending, what stays untouched, and
    /// that nothing is applied until Apply.</summary>
    public string ReviewText()
    {
        var lines = new List<string> { "Review your setup (not yet applied):" };
        if (State.CloudProfile.Length > 0)
        {
            lines.Add($"Cloud account: {State.CloudProfile}" +
                (ActiveProfile.Length > 0 && ActiveProfile != State.CloudProfile ? $" (was: {ActiveProfile})" : ""));
            var profile = Profiles.FirstOrDefault(p => p.Name == State.CloudProfile);
            var recommended = profile?.RecommendedQualityModels;
            foreach (var tier in CloudTierOrder)
            {
                var slot = CloudTierKey(tier);
                var quality = Quality(tier);
                var edited = CloudEdited(tier);
                string model = "";
                if (edited && State.TierPicks.TryGetValue(slot, out var pick))
                {
                    if (pick.Length > 0) lines.Add($"{Label(tier)}: {pick}");
                    else
                    {
                        model = recommended?.GetValueOrDefault(quality) ?? "";
                        lines.Add($"{Label(tier)}: inherit provider default" + (model.Length > 0 ? $" ({model})" : ""));
                    }
                }
                else if (!string.IsNullOrEmpty(model = profile?.EffectiveQualityModels.GetValueOrDefault(quality)
                    ?? recommended?.GetValueOrDefault(quality) ?? ""))
                    lines.Add($"{Label(tier)}: {model} (current)");
            }
        }
        else
        {
            lines.Add("Cloud account: none (cloud steps unchanged).");
        }
        if (State.Preference == "balanced")
            lines.Add("Secondary cloud account: " +
                (State.SecondaryProfile.Length > 0 ? State.SecondaryProfile : "none (use primary)"));
        if (State.UseLocal)
        {
            var downloads = RequiredDownloads();
            lines.Add("Local helpers:");
            foreach (var tier in OpenTierOrder)
            {
                var pick = OpenPickValue(tier);
                var model = pick.Length == 0 ? null : OpenCatalogModel(tier, pick);
                var name = model is not null ? ModelName(model) : pick.Length > 0 ? pick : "no model change";
                lines.Add($"{Label(tier)}: {name}");
            }
            if (downloads.Count > 0)
                lines.Add($"Downloads after confirmation: {string.Join(", ", downloads)}");
            else
                lines.Add("No downloads needed.");
            lines.Add("Local readiness is unverified; runtime checks still apply.");
        }
        lines.Add(State.ReplaceTaskOverrides
            ? "Task assignments follow the selected template."
            : "Existing task overrides take precedence.");
        lines.Add("Nothing is applied until you confirm.");
        return string.Join(Environment.NewLine, lines);
    }

    public List<string> RequiredDownloads()
    {
        var result = new List<string>();
        if (!State.UseLocal || !CatalogOk) return result;
        foreach (var (tier, id) in ChangedOpenPicks())
        {
            var model = OpenCatalogModel(tier, id);
            if (model?.DownloadState == "downloaded") continue;
            var name = model is null ? id : ModelName(model);
            if (!result.Contains(name)) result.Add(name);
        }
        return result;
    }

    private static string Quality(string tier) => tier switch
    {
        "most_capable" => "premium",
        "everyday" => "standard",
        _ => "economy",
    };

    internal static string Label(string tier) => tier switch
    {
        "most_capable" => "Deep reasoning",
        "everyday" => "Everyday development",
        "fast_light" => "Lightweight tasks",
        "fast_light_text" => "Lightweight text",
        "embedding" => "Embeddings",
        _ => tier,
    };

    /// <summary>Explicit apply, mirroring CLI applyConfig ordering: tier
    /// patches, cloud choices, account activation, routing, downloads; the
    /// progress file is cleared only after a successful run. Each error
    /// returns with earlier writes possibly standing (no rollback claimed).</summary>
    public async Task<bool> ApplyAsync(CancellationToken token)
    {
        // Routing is replaced wholesale. Check the reviewed snapshot before any writes.
        Wire.GetCloudProfilesResponse live;
        try
        {
            if (!profilesLoaded || CurrentRouting is null ||
                !CurrentRouting.Equals(await ReadRoutingAsync(token).ConfigureAwait(false)))
            {
                Status = "Routing changed or is unavailable. Refresh setup before applying.";
                return false;
            }
            live = await session.ReadCloudProfilesAsync(token).ConfigureAwait(false);
            if (State.UseLocal)
            {
                var current = await session.ReadConfigAsync(token).ConfigureAwait(false);
                if (config is null || current.OpenRuntime != config.OpenRuntime || !config.ModelTiers.Equals(current.ModelTiers) ||
                    ConfiguredOpenPick(config, "embedding") != ConfiguredOpenPick(current, "embedding"))
                {
                    Status = "Local model settings changed or are unavailable. Refresh setup before applying.";
                    return false;
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Grpc.Core.RpcException or TimeoutException)
        {
            Status = "Could not verify setup. Refresh before applying.";
            return false;
        }
        Profiles = live.Profiles;
        ActiveProfile = live.Active;
        var profile = Profiles.FirstOrDefault(p => p.Name == State.CloudProfile);
        if ((State.CloudProfile.Length > 0 && profile is null) ||
            (State.SecondaryProfile.Length > 0 && !Profiles.Any(p => p.Name == State.SecondaryProfile &&
                (State.Preference != "balanced" || IsBalancedSecondaryAccount(p)))))
        {
            Status = "The selected cloud account is no longer available.";
            return false;
        }

        var hasCloudEdits = profile is not null && CloudTierOrder.Any(CloudEdited);
        if (hasCloudEdits && (!session.CanLogin || session.IsPinned || profile?.HasKey != true))
        {
            Status = "Cloud model choices require a connected account and permission to edit it.";
            return false;
        }

        var patches = BuildPatches();
        foreach (var patch in patches)
        {
            try
            {
                var response = await session.UpdateConfigAsync(patch, token).ConfigureAwait(false);
                if (!response.Success) { Status = "Setup not confirmed by the agent."; return false; }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Grpc.Core.RpcException or TimeoutException)
            {
                Status = "Could not apply configuration.";
                return false;
            }
        }

        if (profile is not null && hasCloudEdits)
        {
            try
            {
                var warning = await ApplyCloudChoicesAsync(profile, token).ConfigureAwait(false);
                if (warning.Length > 0) Status = "Cloud model choices were saved, but the agent could not apply them. Check Cloud accounts in Settings.";
            }
            catch (Exception ex) when (ex is InvalidOperationException or Grpc.Core.RpcException or TimeoutException)
            {
                Status = "Could not save cloud model choices.";
                return false;
            }
        }

        if (profile is not null && ActiveProfile != profile.Name)
        {
            try
            {
                if (!await session.ActivateCloudProfileAsync(profile.Name, token).ConfigureAwait(false))
                {
                    Status = "Activation not confirmed. The profile may have changed.";
                    return false;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Grpc.Core.RpcException or TimeoutException)
            {
                Status = "Could not activate the cloud account.";
                return false;
            }
        }

        if (State.FlowVersion >= 2)
        {
            try
            {
                var assignments = BuildRouting();
                var response = await session.UpdateRoutingAsync(assignments, token).ConfigureAwait(false);
                if (!response.Ok) { Status = "Routing update not confirmed."; return false; }
                if (response.Warning.Length > 0) Status = response.Warning;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Grpc.Core.RpcException or TimeoutException)
            {
                Status = "Could not update routing.";
                return false;
            }
        }

        await EnrollDownloadsAsync(token).ConfigureAwait(false);
        store.Clear();
        State.Step = SetupWizardState.StepDone;
        return true;
    }

    private IEnumerable<(string Tier, string Id)> ChangedOpenPicks()
    {
        if (!State.UseLocal || config is null) yield break;
        foreach (var tier in OpenTierOrder)
        {
            var key = OpenTierKey(tier);
            if (State.TierPicks.TryGetValue(key, out var id) && id.Length > 0 &&
                ConfiguredOpenPick(config, tier) != id)
                yield return (tier, id);
        }
    }

    private List<Wire.UpdateConfigRequest> BuildPatches()
    {
        var patches = new List<Wire.UpdateConfigRequest>();
        foreach (var (tier, id) in ChangedOpenPicks())
            patches.Add(new Wire.UpdateConfigRequest { ModelTierKey = OpenTierKey(tier), ModelTierValue = id });
        if (patches.Count > 0 && config?.OpenRuntime != "llama_server")
            patches.Insert(0, new Wire.UpdateConfigRequest { OpenRuntime = "llama_server" });
        return patches;
    }

    internal string QualityOverride(Wire.CloudProfileInfo profile, string tier)
    {
        if (CloudEdited(tier) && State.TierPicks.TryGetValue(CloudTierKey(tier), out var pick)) return pick;
        // The terminal can persist just the text variant of the shared Economy choice.
        if (tier == "fast_light" && CloudEdited("fast_light_text") &&
            State.TierPicks.TryGetValue(CloudTierKey("fast_light_text"), out pick)) return pick;
        return profile.ModelChoices?.TierOverrides.GetValueOrDefault(Quality(tier)) ?? "";
    }

    private bool CloudEdited(string tier) => State.CloudPicksEdited.GetValueOrDefault(CloudTierKey(tier)) ||
        State.CloudPicksEdited.GetValueOrDefault(tier);

    private async Task<string> ApplyCloudChoicesAsync(Wire.CloudProfileInfo profile, CancellationToken token)
    {
        // Both lightweight tiers share one Economy override; conflicting edits are rejected.
        if (CloudEdited("fast_light") && CloudEdited("fast_light_text") &&
            State.TierPicks.TryGetValue(CloudTierKey("fast_light"), out var fast) &&
            State.TierPicks.TryGetValue(CloudTierKey("fast_light_text"), out var fastText) &&
            fast.Length > 0 && fastText.Length > 0 && fast != fastText)
            throw new InvalidOperationException("Lightweight tiers must share one model.");
        var choices = profile.ModelChoices?.Clone() ?? new Wire.ProfileModelChoices();
        foreach (var tier in CloudTierOrder)
        {
            var slot = CloudTierKey(tier);
            if (!CloudEdited(tier)) continue;
            if (!State.TierPicks.TryGetValue(slot, out var value)) continue;
            var quality = Quality(tier);
            if (value.Length == 0) choices.TierOverrides.Remove(quality);
            else choices.TierOverrides[quality] = value;
        }
        var response = await session.SaveCloudProfileAsync(new Wire.CloudProfileInfo
        {
            Name = profile.Name,
            Flavor = profile.Flavor,
            Backend = profile.Backend,
            BaseUrl = profile.BaseUrl,
            Route = profile.Route,
            Provider = profile.Provider,
            Region = profile.Region,
            AwsProfile = profile.AwsProfile,
            ModelChoices = choices,
        }, createOnly: false, token).ConfigureAwait(false);
        if (!response.Ok) throw new InvalidOperationException("Profile update rejected.");
        return response.Warning;
    }

    /// <summary>Builds the routing preview from the selected preference,
    /// preserving existing task overrides unless ReplaceTaskOverrides.</summary>
    public Wire.RoutingAssignments BuildRouting()
    {
        var draft = CurrentRouting?.Clone() ?? new Wire.RoutingAssignments();
        draft.Primary = State.Preference == "local" ? "" : State.CloudProfile;
        draft.Secondary = State.Preference == "local" ? "" : State.SecondaryProfile;
        string FilterBackups(string account, Google.Protobuf.Collections.RepeatedField<string> backups, string legacy)
        {
            if (backups.Count == 0 && legacy.Length > 0) backups.Add(legacy);
            var keep = backups.Where(name => account.Length > 0 && name.Length > 0 && name != account &&
                !State.ExcludedProfiles.Contains(name) && Profiles.Any(p => p.Name == name)).Distinct().ToArray();
            backups.Clear();
            backups.AddRange(keep);
            return keep.FirstOrDefault() ?? "";
        }
        draft.PrimaryBackup = FilterBackups(draft.Primary, draft.PrimaryBackups, draft.PrimaryBackup);
        draft.SecondaryBackup = FilterBackups(draft.Secondary, draft.SecondaryBackups, draft.SecondaryBackup);
        if (State.Preference == "local")
        {
            draft.SecondaryRedirect = "local";
            draft.LocalRedirect = "";
        }
        else
        {
            draft.SecondaryRedirect = draft.Secondary.Length == 0 ? "primary" : "";
            draft.LocalRedirect = State.UseLocal ? "" : (draft.Secondary.Length > 0 ? "secondary" : "primary");
        }
        foreach (var task in TaskNames)
        {
            if (!State.ReplaceTaskOverrides && draft.Tasks.ContainsKey(task)) continue;
            var destination = State.Preference switch
            {
                "local" => "local",
                "balanced" when task is "compaction" or "project_organizer" or "watchdog" => "local",
                "balanced" when task is "dispatch" or "reconnaissance" or "mechanical_development" or "git_land" => "secondary",
                _ => "primary",
            };
            draft.Tasks[task] = new Wire.TaskModelAssignment { Destination = destination };
        }
        return draft;
    }

    internal static readonly string[] TaskNames =
    [
        "chat", "compaction", "project_organizer", "dispatch", "reconnaissance", "mechanical_development",
        "investigation", "implementation", "review", "research", "git_land", "watchdog",
    ];

    /// <summary>Best-effort download enrollment, mirroring CLI
    /// enrollOpenDownloads: failures surface in status, never fail apply.</summary>
    public async Task EnrollDownloadsAsync(CancellationToken token)
    {
        if (!State.UseLocal || !CatalogOk) return;
        foreach (var (tier, id) in ChangedOpenPicks())
        {
            var model = OpenCatalogModel(tier, id);
            var modelId = model?.Id ?? id;
            if (model is not null && model.DownloadState == "downloaded") continue;
            try
            {
                if (!await session.EnrollDownloadAsync("llama_server", modelId, token).ConfigureAwait(false))
                    Status = $"Could not start the download for {model?.DisplayName ?? modelId}. Track progress in models.";
            }
            catch (Exception ex) when (ex is InvalidOperationException or Grpc.Core.RpcException or TimeoutException)
            {
                Status = $"Could not start the download for {model?.DisplayName ?? modelId}. Track progress in models.";
            }
        }
    }

    public void Persist()
    {
        try { store.Save(State); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Cancel/abandon: unconfirmed choices are discarded and progress
    /// cleared; connected accounts and applied settings persist.</summary>
    public void Abandon()
    {
        store.Clear();
        Status = "Setup cancelled. Connected accounts and settings are unchanged.";
    }

    /// <summary>Resume-aware construction: a persisted run (including one at
    /// done, pre-apply) resumes in place; anything else starts fresh.</summary>
    public static async Task<SetupWizardFlow> StartAsync(ISetupWizardSession session, SetupWizardStore store, CancellationToken token)
    {
        SetupWizardState? loaded = null;
        try { loaded = store.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var state = loaded ?? SetupWizardState.Fresh();
        var resumed = loaded is not null;
        state.NormalizeForResume();
        var flow = new SetupWizardFlow(session, store, state, resumed);
        await flow.DiscoverAsync(token).ConfigureAwait(false);
        return flow;
    }
}
