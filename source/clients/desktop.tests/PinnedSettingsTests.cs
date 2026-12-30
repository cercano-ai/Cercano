using System.Text.Json;
using Grpc.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

// A pinned owner edits shared settings as the terminal does: the ordinary RPCs, bound to the
// exact owner and enrolled terminal. Uses the real AgentSession over loopback gRPC.
[Collection("Credential environment")]
public sealed class PinnedSettingsTests
{
    private const string Chat = "fixture-chat", Epoch = "fixture-epoch";

    [Fact]
    public Task OwnerSavesGeneralSettingsAndReadsThemBack() => WithSessionAsync(false, async (agent, session, token) =>
    {
        var page = await LoadGeneralAsync(session, token);
        Assert.False(page.State.Values!.Shutdown); // false is a value, not missing support
        Assert.True(page.State.CanWrite, page.State.Message);
        await page.ApplyAsync(page.State.Values with { Shutdown = true });

        Assert.Equal(new Wire.UpdateConfigRequest { AgentShutdownOnLastClient = "true" }, Assert.Single(agent.Settings!.Writes));
        Assert.Equal(StatusCode.OK, Assert.Single(agent.Settings.Admissions));
        Assert.True(page.State.Values!.Shutdown);
        Assert.Contains("verified", page.State.Message);
    });

    [Fact]
    public Task OwnerSavesRoutingWithTheConditionalUpdate() => WithSessionAsync(false, async (agent, session, token) =>
    {
        var before = (await session.ReadRoutesAsync(token)).Assignments;
        Assert.Equal("Routing saved.", await session.SaveRoutesAsync(before, Routes("beta"), token));
        Assert.Equal(new Wire.CompareAndUpdateRoutingRequest { Expected = Routes("alpha"), Assignments = Routes("beta") },
            Assert.Single(agent.RoutingUpdates));
        Assert.Equal(StatusCode.OK, Assert.Single(agent.Settings!.Admissions));
    });

    [Theory]
    [InlineData("tier")]
    [InlineData("ollama")]
    public Task OwnerSavesModelTierAndOllamaAddress(string field) => WithSessionAsync(false, async (agent, session, token) =>
    {
        IGeneralConfigSession config = session;
        var patch = field == "tier"
            ? new Wire.UpdateConfigRequest { ModelTierKey = "ollama.everyday", ModelTierValue = "fixture-model" }
            : new Wire.UpdateConfigRequest { OllamaUrl = "http://fixture:11434" };
        Assert.True((await config.UpdateGeneralConfigAsync(patch, token)).Success);
        var saved = await config.ReadGeneralConfigAsync(token);
        Assert.Equal(patch, Assert.Single(agent.Settings!.Writes));
        if (field == "tier") Assert.Equal("fixture-model", saved.ModelTiers["ollama.everyday"]);
        else Assert.Equal("http://fixture:11434", saved.OllamaUrl);
    });

    [Fact]
    public Task RuntimeSwitchAndRestartOnlySettingsStayRefused() => WithSessionAsync(false, async (agent, session, token) =>
    {
        IGeneralConfigSession config = session;
        foreach (var patch in new Wire.UpdateConfigRequest[]
        {
            new() { OpenRuntime = "llama_server" }, new() { OpenDefaultModel = "fixture.gguf" },
            new() { LlamaContextSize = "8192" }, new() { LlamaGpuLayers = "all" },
            new() { OllamaUrl = "http://fixture:11434", OpenRuntime = "ollama" }
        })
            await Assert.ThrowsAsync<InvalidOperationException>(() => config.UpdateGeneralConfigAsync(patch, token));
        // Setup applies several writes in sequence; it must not stop halfway on a pinned host.
        await Assert.ThrowsAsync<InvalidOperationException>(() => ((ISetupWizardSession)session)
            .UpdateConfigAsync(new() { ModelTierKey = "ollama.everyday", ModelTierValue = "fixture-model" }, token));
        Assert.DoesNotContain(LoopbackAgent.UpdateConfigPath, agent.Calls);
    });

    [Fact]
    public Task ViewerCannotWriteSettings() => WithSessionAsync(true, async (agent, session, token) =>
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ((IGeneralConfigSession)session).UpdateGeneralConfigAsync(new() { ToolLoopMaxIterations = "9" }, token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SaveRoutesAsync(Routes("alpha"), Routes("beta"), token));
        Assert.DoesNotContain(LoopbackAgent.UpdateConfigPath, agent.Calls);
        Assert.Empty(agent.RoutingUpdates);
    });

    [Fact]
    public Task RevokedOwnerSendsNothing() => WithSessionAsync(false, async (agent, session, token) =>
    {
        agent.Revoke.SetResult();
        await session.ControlLost.WaitAsync(token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ((IGeneralConfigSession)session).UpdateGeneralConfigAsync(new() { ToolLoopMaxIterations = "9" }, token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SaveRoutesAsync(Routes("alpha"), Routes("beta"), token));
        Assert.DoesNotContain(LoopbackAgent.UpdateConfigPath, agent.Calls);
        Assert.Empty(agent.RoutingUpdates);
    });

    [Fact]
    public Task AgentRefusesAStaleOwnerOnceAndNothingIsSaved() => WithSessionAsync(false, async (agent, session, token) =>
    {
        var page = await LoadGeneralAsync(session, token);
        agent.Settings!.Epoch = "replacement-epoch";
        await page.ApplyAsync(page.State.Values! with { Shutdown = true });
        Assert.Equal(StatusCode.FailedPrecondition, Assert.Single(agent.Settings.Admissions));
        Assert.Empty(agent.Settings.Writes);
        Assert.False(page.State.CanWrite);
        Assert.DoesNotContain("verified.", page.State.Message);
    });

    private static async Task<GeneralConfig> LoadGeneralAsync(AgentSession session, CancellationToken token)
    {
        var workspace = new WorkspaceViewModel();
        await workspace.LoadAsync(session, session.Address, token);
        await workspace.HistoryLoaded.WaitAsync(token);
        var page = new GeneralConfig(workspace, _ => { });
        await page.RefreshAsync(token);
        return page;
    }

    private static Wire.RoutingAssignments Routes(string primary) => new() { Primary = primary };

    private static async Task WithSessionAsync(bool observe, Func<LoopbackAgent, AgentSession, CancellationToken, Task> test)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var identity = new Wire.GetDevelopmentHostIdentityResponse
        { HostInstance = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", SchemaVersion = 1 };
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, viewer: new(identity),
            routing: new(new() { Assignments = Routes("alpha") }, new() { Assignments = Routes("beta") }));
        agent.Settings = new(new()
        {
            OpenRuntime = "ollama", OllamaUrl = "http://localhost:11434", SupportsLlamaSettings = true,
            WatchdogMode = "strict", WatchdogEscalateAfter = "2", ToolLoopMaxIterations = 40, EditPermissions = new() { AllFields = true }
        }, Chat, Epoch);
        var root = Directory.CreateTempSubdirectory("pinned-settings-fixture-");
        try
        {
            var tokenFile = Path.Combine(root.FullName, "token");
            var selection = Path.Combine(root.FullName, "selection.json");
            await File.WriteAllTextAsync(tokenFile, new string('a', 64), timeout.Token);
            File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await File.WriteAllTextAsync(selection, JsonSerializer.Serialize(new
            {
                Endpoint = agent.Address, TokenFile = tokenFile, Conversation = Chat, Epoch,
                Identity = new { Host = identity.HostInstance, identity.Build, identity.Contract, Schema = 1,
                    Store = Path.Combine(root.FullName, "store") }
            }), timeout.Token);
            using var session = await AgentSession.AttachPinnedAsync(selection, timeout.Token, observe: observe);
            await test(agent, session, timeout.Token);
        }
        finally
        {
            await timeout.CancelAsync();
            root.Delete(recursive: true);
        }
    }
}
