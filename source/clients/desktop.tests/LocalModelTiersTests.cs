using Grpc.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

public sealed class LocalModelTiersTests
{
    private static LocalModelTiers.Slot Vision => LocalModelTiers.Slots.Single(s => s.Tier == "vision");
    private static LocalModelTiers.Slot Embedding => LocalModelTiers.Slots.Single(s => s.Tier == "embedding");

    [Fact]
    public async Task UsesExactOpenSlotsAndCliCandidates()
    {
        var agent = new Fixture { Config = new() { Port = "123", EmbeddingModel = "Legacy embed" } };
        agent.Config.ModelTiers.Add("llama_server.vision", "Current vision");
        agent.Config.ModelTiers.Add("ollama.vision", "Inactive vision");
        agent.Config.ModelTiers.Add("llama_server.fast", "Not a slot");
        agent.Inventory.Models.Add(new Wire.RuntimeModel { Id = "Fallback", DownloadState = "DOWNLOADED", Runtime = "ollama" });
        agent.Inventory.Models.Add(new Wire.RuntimeModel { DisplayName = "In progress", DownloadState = "downloading" });
        agent.Inventory.Models.Add(new Wire.RuntimeModel { DisplayName = "Hosted", Acquisition = "serve", DownloadState = "downloaded" });
        agent.Engine.Models.Add(new Wire.ModelInfo { Name = "Engine embed" });
        var snapshot = await agent.ReadAsync();

        Assert.Equal(new[] { "most_capable", "everyday", "fast_light", "fast_light_text", "vision", "embedding" }
            .Select(s => $"llama_server.{s}"), LocalModelTiers.Slots.Select(snapshot.Key));
        Assert.Equal("Current vision", snapshot.Effective(Vision));
        Assert.Equal("Legacy embed", snapshot.Effective(Embedding));
        Assert.Equal(new[] { "New vision", "Fallback" }, snapshot.Candidates(Vision).Select(c => c.Value));
        Assert.Equal(new[] { "Engine embed", "New vision", "Fallback" }, snapshot.Candidates(Embedding).Select(c => c.Value));
    }

    [Fact]
    public async Task VisionSetIsSparseAndVerifiedByEffectiveValue()
    {
        var agent = new Fixture { IsPinned = true, After = Config("llama_server", "New vision") };
        agent.Config.EditPermissions = agent.After.EditPermissions = new() { AllFields = true };
        var snapshot = await agent.ReadAsync();
        var result = await ApplyAsync(agent, snapshot, snapshot.Candidates(Vision).Single());

        Assert.Equal(new Wire.UpdateConfigRequest { ModelTierKey = "llama_server.vision", ModelTierValue = "New vision" },
            Assert.Single(agent.Patches));
        Assert.Equal(LocalModelTiers.Outcome.Saved, result.Outcome);
        Assert.Equal("New vision", result.Readback!.Effective(Vision));
        Assert.Equal(3, agent.ConfigReads);
    }

    [Theory]
    [InlineData("Catalog default")]
    [InlineData("Old vision")]
    [InlineData("")]
    public async Task ClearReadsEffectiveValueEvenWhenUnchangedOrEmpty(string effective)
    {
        var agent = new Fixture { After = Config("llama_server", effective) };
        var result = await ApplyAsync(agent, await agent.ReadAsync(), null);

        Assert.Equal(new Wire.UpdateConfigRequest { ModelTierKey = "llama_server.vision", ModelTierValue = "-" },
            Assert.Single(agent.Patches));
        Assert.Equal(LocalModelTiers.Outcome.ClearAccepted, result.Outcome);
        Assert.Equal(effective, result.Readback!.Effective(Vision));
        Assert.Equal(3, agent.ConfigReads);
    }

    [Theory]
    [InlineData("runtime")]
    [InlineData("effective")]
    [InlineData("candidate identity")]
    [InlineData("candidate download")]
    [InlineData("scope")]
    [InlineData("cancelled")]
    public async Task RejectsStaleAndReadOnlyChoicesBeforeUpdating(string change)
    {
        var agent = new Fixture();
        var snapshot = await agent.ReadAsync();
        using var cancellation = new CancellationTokenSource();
        var current = true;
        switch (change)
        {
            case "runtime": agent.Config.OpenRuntime = "ollama"; break;
            case "effective": agent.Config.ModelTiers["llama_server.vision"] = "Changed"; break;
            case "candidate identity": agent.Inventory.Models[0].Id = "replacement"; break;
            case "candidate download": agent.Inventory.Models[0].DownloadState = "downloading"; break;
            case "scope": agent.OnConfigRead = () => current = false; break;
            case "cancelled": cancellation.Cancel(); break;
        }
        var result = await snapshot.ApplyAsync(agent, agent, Vision, snapshot.Candidates(Vision).Single(),
            () => current, cancellation.Token);

        Assert.Equal(LocalModelTiers.Outcome.Stale, result.Outcome);
        Assert.Empty(agent.Patches);
    }

    [Theory]
    [InlineData("mismatch", 3)]
    [InlineData("runtime changed", 3)]
    [InlineData("refused", 2)]
    [InlineData("readback failure", 3)]
    [InlineData("update failure", 2)]
    public async Task DoesNotRetryOrConfirmAnUnverifiedWrite(string failure, int reads)
    {
        var agent = new Fixture { After = Config(failure == "runtime changed" ? "ollama" : "llama_server", "Wrong vision") };
        agent.Refuse = failure == "refused";
        agent.FailReadback = failure == "readback failure";
        agent.FailUpdate = failure == "update failure";
        var snapshot = await agent.ReadAsync();
        var candidate = snapshot.Candidates(Vision).Single();
        if (agent.FailReadback || agent.FailUpdate)
            await Assert.ThrowsAsync<RpcException>(() => ApplyAsync(agent, snapshot, candidate));
        else
        {
            var result = await ApplyAsync(agent, snapshot, candidate);
            Assert.Equal(agent.Refuse ? LocalModelTiers.Outcome.Refused : LocalModelTiers.Outcome.Unverified, result.Outcome);
        }
        Assert.Single(agent.Patches);
        Assert.Equal(reads, agent.ConfigReads);
    }

    private static Task<LocalModelTiers.Result> ApplyAsync(Fixture agent, LocalModelTiers snapshot, LocalModelTiers.Candidate? candidate) =>
        snapshot.ApplyAsync(agent, agent, Vision, candidate, () => true, default);

    private static Wire.GetConfigResponse Config(string runtime, string vision)
    {
        var config = new Wire.GetConfigResponse { OpenRuntime = runtime };
        if (vision != "") config.ModelTiers.Add($"{runtime}.vision", vision);
        return config;
    }

    private sealed class Fixture : IGeneralConfigSession, ILocalModelsSession, ILocalEmbeddingModelsSession
    {
        public bool IsPinned { get; set; }
        public Wire.GetConfigResponse Config { get; set; } = LocalModelTiersTests.Config("llama_server", "Old vision");
        public Wire.GetConfigResponse? After { get; init; }
        public bool Refuse { get; set; }
        public bool FailReadback { get; set; }
        public bool FailUpdate { get; set; }
        public Action? OnConfigRead { get; set; }
        public int ConfigReads { get; private set; }
        public List<Wire.UpdateConfigRequest> Patches { get; } = [];
        public Wire.ListModelsResponse Engine { get; } = new();
        public Wire.ListRuntimeModelsResponse Inventory { get; } = new()
        {
            Models = { new Wire.RuntimeModel { Id = "fixture", DisplayName = "New vision", Runtime = "llama_server", DownloadState = "downloaded" } }
        };

        public async Task<LocalModelTiers> ReadAsync() => Assert.IsType<LocalModelTiers>(
            await LocalModelTiers.ReadAsync(this, this, Inventory, default));

        public Task<Wire.ListRuntimeModelsResponse> ListRuntimeModelsAsync(CancellationToken token) => Task.FromResult(Inventory.Clone());
        public Task<Wire.ListModelsResponse> ListEmbeddingCandidatesAsync(CancellationToken token) => Task.FromResult(Engine.Clone());
        public Task<Wire.GetConfigResponse> ReadGeneralConfigAsync(CancellationToken token)
        {
            ConfigReads++;
            OnConfigRead?.Invoke();
            if (FailReadback && Patches.Count > 0) throw new RpcException(new Status(StatusCode.Unavailable, "fixture"));
            return Task.FromResult(Config.Clone());
        }
        public Task<Wire.UpdateConfigResponse> UpdateGeneralConfigAsync(Wire.UpdateConfigRequest patch, CancellationToken token)
        {
            Patches.Add(patch.Clone());
            if (FailUpdate) throw new RpcException(new Status(StatusCode.Unavailable, "fixture"));
            if (!Refuse && After != null) Config = After;
            return Task.FromResult(new Wire.UpdateConfigResponse { Success = !Refuse });
        }
    }
}
