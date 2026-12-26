using Cercano.Desktop;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class WorkspaceFooterTests
{
    private static Agent.RoutingSnapshot Snapshot(
        string primary = "work", string secondary = "", string secondaryRedirect = "", string localRedirect = "",
        (string Task, string Destination, string Quality)? chat = null,
        (string Task, string Destination, string Quality)? dispatch = null,
        (string Name, string Premium, string Standard)? profile = null)
    {
        var snapshot = new Agent.RoutingSnapshot
        {
            Assignments = new Agent.RoutingAssignments
            {
                Primary = primary, Secondary = secondary,
                SecondaryRedirect = secondaryRedirect, LocalRedirect = localRedirect
            }
        };
        if (chat is { } c) snapshot.Assignments.Tasks[c.Task] =
            new Agent.TaskModelAssignment { Destination = c.Destination, Quality = c.Quality };
        if (dispatch is { } d) snapshot.Assignments.Tasks[d.Task] =
            new Agent.TaskModelAssignment { Destination = d.Destination, Quality = d.Quality };
        if (profile is { } p) snapshot.Profiles.Add(new Agent.CloudProfileInfo
        {
            Name = p.Name,
            EffectiveQualityModels = { { "premium", p.Premium }, { "standard", p.Standard } }
        });
        return snapshot;
    }

    private static Agent.GetConfigResponse Config(string openModel = "qwen3:8b", string runtime = "llama_server",
        params (string Key, string Value)[] tiers)
    {
        var cfg = new Agent.GetConfigResponse { OpenModel = openModel, OpenRuntime = runtime };
        foreach (var (key, value) in tiers) cfg.ModelTiers[key] = value;
        return cfg;
    }

    [Fact]
    public void ChipsResolveDestinationModelsAtTaskQualities()
    {
        var slots = WorkspaceViewModel.HeaderSlots(
            Snapshot(profile: ("work", "gpt-6-astra", "glm-4.5-air"),
                secondary: "work",
                chat: ("chat", "primary", "premium"),
                dispatch: ("dispatch", "secondary", "standard")),
            Config());
        Assert.Equal("gpt-6-astra", slots[0].Model);
        Assert.Equal("glm-4.5-air", slots[1].Model);
        Assert.True(slots[0].First);
        Assert.False(slots[1].First);
    }

    [Fact]
    public void MissingBindingsStayMissingAndLocalChipIsOptional()
    {
        var slots = WorkspaceViewModel.HeaderSlots(Snapshot(), Config(openModel: ""));
        Assert.Equal("—", slots[0].Model);
        Assert.Equal("—", slots[1].Model);
        Assert.Equal(2, slots.Count);
    }

    [Fact]
    public void RedirectsPreserveQuality()
    {
        // Secondary redirects to local: the secondary chip shows the local
        // everyday tier model, not a cloud profile.
        var slots = WorkspaceViewModel.HeaderSlots(
            Snapshot(profile: ("work", "gpt-6-astra", "glm-4.5-air"), secondaryRedirect: "local"),
            Config(tiers: ("llama_server.everyday", "qwen3:8b")));
        Assert.Equal("gpt-6-astra", slots[0].Model);
        Assert.Equal("qwen3:8b", slots[1].Model);
    }

    [Fact]
    public void LocalChipsFallBackToTheOpenModel()
    {
        // CLI "local primary member honors chat quality": the reserved local
        // member resolves through the quality's tier slot, falling back to the
        // open model when the slot is unset.
        var slots = WorkspaceViewModel.HeaderSlots(
            Snapshot(primary: "local",
                chat: ("chat", "local", "economy"),
                secondary: "work",
                dispatch: ("dispatch", "secondary", "standard"),
                profile: ("work", "gpt-6-astra", "glm-4.5-air")),
            Config(openModel: "fallback-model", tiers: ("llama_server.fast_light", "qwen2:1b")));
        Assert.Equal("qwen2:1b", slots[0].Model);
        Assert.Equal("glm-4.5-air", slots[1].Model);
    }

    [Fact]
    public void ChipsResolveFixedDestinationsNotTaskDestinations()
    {
        // Chips 1 and 2 always resolve the primary and secondary destinations
        // respectively; the chat/dispatch tasks supply quality only, so
        // swapped task destinations must not swap the chips.
        var snapshot = Snapshot(primary: "work", secondary: "edge",
            chat: ("chat", "secondary", "premium"),
            dispatch: ("dispatch", "primary", "standard"));
        snapshot.Profiles.Add(new Agent.CloudProfileInfo
        {
            Name = "work",
            EffectiveQualityModels = { { "premium", "gpt-6-astra" }, { "standard", "glm-4.5-air" } }
        });
        snapshot.Profiles.Add(new Agent.CloudProfileInfo
        {
            Name = "edge",
            EffectiveQualityModels = { { "premium", "edge-premium" }, { "standard", "edge-standard" } }
        });
        var slots = WorkspaceViewModel.HeaderSlots(snapshot, Config());
        Assert.Equal("gpt-6-astra", slots[0].Model);
        Assert.Equal("edge-standard", slots[1].Model);
    }

    [Fact]
    public void ReservedLocalMemberFallsBackToTheOpenModel()
    {
        // The reserved "local" member binds a destination to the open runtime
        // even without a redirect (no cloud profile ever carries that name);
        // an unset tier slot falls back to the open model, and a missing
        // open model resolves to nothing.
        var slots = WorkspaceViewModel.HeaderSlots(
            Snapshot(primary: "local", secondary: "work",
                profile: ("work", "gpt-6-astra", "glm-4.5-air"),
                chat: ("chat", "primary", "economy"),
                dispatch: ("dispatch", "secondary", "standard")),
            Config(openModel: "fallback-model"));
        Assert.Equal("fallback-model", slots[0].Model);
        Assert.Equal("glm-4.5-air", slots[1].Model);

        var missing = WorkspaceViewModel.HeaderSlots(
            Snapshot(primary: "local", chat: ("chat", "primary", "economy")),
            Config(openModel: ""));
        Assert.Equal("—", missing[0].Model);
    }

    [Fact]
    public void ValidChainedRedirectResolvesToFinalDestination()
    {
        // secondary -> local -> primary is a valid chain: the secondary chip
        // resolves the final destination's member at the dispatch quality.
        var slots = WorkspaceViewModel.HeaderSlots(
            Snapshot(profile: ("work", "gpt-6-astra", "glm-4.5-air"),
                secondary: "work", secondaryRedirect: "local", localRedirect: "primary",
                dispatch: ("dispatch", "secondary", "standard")),
            Config());
        Assert.Equal("gpt-6-astra", slots[0].Model);
        Assert.Equal("glm-4.5-air", slots[1].Model);
    }

    [Fact]
    public void InvalidRedirectsAndCyclesFailClosed()
    {
        var invalid = WorkspaceViewModel.HeaderSlots(
            Snapshot(profile: ("work", "gpt-6-astra", "glm-4.5-air"), secondaryRedirect: "bogus",
                chat: ("chat", "primary", "premium"), dispatch: ("dispatch", "secondary", "standard")),
            Config());
        Assert.Equal("—", invalid[0].Model);
        Assert.Equal("—", invalid[1].Model);

        var cycle = WorkspaceViewModel.HeaderSlots(
            Snapshot(profile: ("work", "gpt-6-astra", "glm-4.5-air"),
                secondaryRedirect: "local", localRedirect: "secondary",
                chat: ("chat", "primary", "premium"), dispatch: ("dispatch", "secondary", "standard")),
            Config());
        Assert.Equal("—", cycle[0].Model);
        Assert.Equal("—", cycle[1].Model);
    }

    [Fact]
    public void ChipLabelsStripTransportNamespaces()
    {
        var slots = WorkspaceViewModel.HeaderSlots(
            Snapshot(profile: ("work", "llama_server:catalog:qwen3:8b", "")),
            Config(openModel: "mistralrs:catalog:phi4"));
        Assert.Equal("qwen3:8b", slots[0].Model);
        Assert.Equal("phi4", slots[2].Model);
    }

    [Fact]
    public void TokenCountsFormatLikeTheStudy()
    {
        Assert.Equal("0", WorkspaceViewModel.FormatTokens(0));
        Assert.Equal("999", WorkspaceViewModel.FormatTokens(999));
        Assert.Equal("27.8k", WorkspaceViewModel.FormatTokens(27800));
        Assert.Equal("131.1k", WorkspaceViewModel.FormatTokens(131072));
    }
}
