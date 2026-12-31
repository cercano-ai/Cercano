using Grpc.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class RoutingSessionTests
{
    [Theory]
    [InlineData(false, "No routing changes.")]
    [InlineData(true, "Local and Secondary cannot redirect to each other.")]
    public async Task NoOpOrRedirectCycleDoesNotWrite(bool cycle, string expectedMessage)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var initial = InitialSnapshot();
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, routing: new(initial));
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        IRoutingSession routing = session;
        var expected = (await routing.ReadRoutesAsync(timeout.Token)).Assignments;
        var draft = expected.Clone();
        if (cycle)
            draft.LocalRedirect = "secondary"; // Secondary already redirects to Local.

        Assert.Equal(expectedMessage, await routing.SaveRoutesAsync(expected, draft, timeout.Token));

        Assert.Empty(agent.RoutingUpdates);
        Assert.Equal(LoopbackAgent.GetCloudProvidersPath, Assert.Single(agent.Calls));
    }

    [Theory]
    [InlineData("", "Routing saved.")]
    [InlineData("Provider failed: /fixture/private-config (token=fixture-secret)",
        "Routing saved, but the agent could not apply all changes.")]
    public async Task SaveSendsFullCompareAndUpdateAndVerifiesReadback(string warning, string expectedMessage)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var initial = InitialSnapshot();
        var draft = DraftAssignments();
        var readback = new Wire.RoutingSnapshot { Assignments = draft.Clone() };
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, routing: new(initial, readback, Warning: warning));
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        IRoutingSession routing = session;
        var baseline = await routing.ReadRoutesAsync(timeout.Token);
        Assert.Equal(initial, baseline);
        var sent = new Wire.CompareAndUpdateRoutingRequest
        {
            Expected = initial.Assignments.Clone(), Assignments = draft.Clone()
        };

        var message = await routing.SaveRoutesAsync(baseline.Assignments, draft, timeout.Token);

        Assert.Equal(expectedMessage, message);
        if (warning.Length != 0)
        {
            Assert.DoesNotContain("/fixture/private-config", message);
            Assert.DoesNotContain("fixture-secret", message);
        }
        Assert.Equal(sent, Assert.Single(agent.RoutingUpdates));
        AssertWriteAndReadback(agent);
    }

    [Theory]
    [InlineData(StatusCode.Aborted, "Routing changed on the agent. Review the new settings before saving.")]
    [InlineData(StatusCode.Unimplemented, "Update the agent to save routing changes.")]
    public async Task SaveDoesNotRetryOrFallBack(StatusCode status, string expectedMessage)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var initial = InitialSnapshot();
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, routing: new(initial, UpdateStatus: status));
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        IRoutingSession routing = session;
        var expected = (await routing.ReadRoutesAsync(timeout.Token)).Assignments;

        Assert.Equal(expectedMessage, await routing.SaveRoutesAsync(expected, DraftAssignments(), timeout.Token));

        Assert.Single(agent.RoutingUpdates);
        Assert.Equal(new[] { LoopbackAgent.GetCloudProvidersPath, LoopbackAgent.CompareAndUpdateRoutingPath }, agent.Calls.ToArray());
    }

    [Theory]
    [InlineData(false, "The saved routes differ from the requested settings. Review the current routes.")]
    [InlineData(true, "The agent accepted the changes, but the saved routes could not be verified.")]
    public async Task SaveReportsMismatchedOrMissingReadback(bool missingRouting, string expectedMessage)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var initial = InitialSnapshot();
        var draft = DraftAssignments();
        var different = draft.Clone();
        // Keep all profile slots and redirects identical; only a nested task assignment differs.
        different.Tasks["dispatch"].Quality = "standard";
        var readback = missingRouting ? null : new Wire.RoutingSnapshot { Assignments = different };
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, routing: new(initial, readback));
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        IRoutingSession routing = session;
        var expected = (await routing.ReadRoutesAsync(timeout.Token)).Assignments;

        Assert.Equal(expectedMessage, await routing.SaveRoutesAsync(expected, draft, timeout.Token));

        Assert.Single(agent.RoutingUpdates);
        AssertWriteAndReadback(agent);
    }

    [Fact]
    public async Task ReadRoutesSnapshotCarriesQualityModelsForHeaderSlots()
    {
        // Regression port of configuredHeaderModels (source/clients/cli/internal/
        // ui/header_models.go): ReadRoutesAsync rebuilt each profile with only
        // Name and Provider, dropping EffectiveQualityModels, so the header chips
        // (WorkspaceViewModel.HeaderSlots) resolved to "—" even though
        // GetCloudProviders carried them. It also ordered provider profiles
        // before custom ones, while the CLI appends custom profiles first, so a
        // name shared by a provider profile and a custom profile must resolve to
        // the custom entry ("fixture-shared" exists in both here).
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var providerCatalog = new Wire.CloudProvider
        {
            Id = "fixture-vendor",
            Label = "fixture vendor",
            Profiles =
            {
                new Wire.CloudProfileInfo
                {
                    Name = "fixture-work",
                    EffectiveQualityModels = { { "premium", "fixture-vendor/gpt-work-premium" } }
                },
                new Wire.CloudProfileInfo
                {
                    Name = "fixture-shared",
                    EffectiveQualityModels =
                    {
                        { "premium", "fixture-vendor/provider-premium" }, { "standard", "fixture-vendor/provider-standard" }
                    }
                }
            }
        };
        var customShared = new Wire.CloudProfileInfo
        {
            Name = "fixture-shared",
            EffectiveQualityModels = { { "premium", "custom-shared-premium" }, { "standard", "custom-shared-standard" } }
        };
        var initial = new Wire.RoutingSnapshot
        {
            Assignments = new Wire.RoutingAssignments
            {
                Primary = "fixture-work",
                Secondary = "fixture-shared",
                Tasks =
                {
                    { "chat", new Wire.TaskModelAssignment { Destination = "primary", Quality = "premium" } },
                    { "dispatch", new Wire.TaskModelAssignment { Destination = "secondary", Quality = "standard" } }
                }
            },
            Profiles = { customShared }
        };
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token,
            routing: new(initial, Providers: new[] { providerCatalog }));
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        IRoutingSession routing = session;

        var snapshot = await routing.ReadRoutesAsync(timeout.Token);
        var slots = WorkspaceViewModel.HeaderSlots(snapshot, new Wire.GetConfigResponse
        {
            OpenModel = "llama_server:catalog:qwen3-8b"
        });

        // Probe: every profile that survives ReadRoutesAsync must still carry the
        // effective quality maps the RPC returned (the regression's root cause).
        Assert.True(snapshot.Profiles.All(p => p.EffectiveQualityModels.Count > 0),
            $"ReadRoutesAsync dropped EffectiveQualityModels: [{string.Join(", ", snapshot.Profiles.Select(p => $"{p.Name}={p.EffectiveQualityModels.Count}"))}]; " +
            $"header slots [{string.Join(" | ", slots.Select(s => $"{s.Role}={s.Model}"))}].");

        Assert.Equal(new[] { "gpt-work-premium", "custom-shared-standard", "qwen3-8b" },
            slots.Select(s => s.Model).ToArray());
        Assert.Equal(new[] { "Primary", "Secondary", "Local" }, slots.Select(s => s.Role).ToArray());
        Assert.Equal(new[] { true, false, false }, slots.Select(s => s.First).ToArray());
        Assert.Equal(LoopbackAgent.GetCloudProvidersPath, Assert.Single(agent.Calls));
    }

    private static void AssertWriteAndReadback(LoopbackAgent agent) => Assert.Equal(new[]
    {
        LoopbackAgent.GetCloudProvidersPath, LoopbackAgent.CompareAndUpdateRoutingPath, LoopbackAgent.GetCloudProvidersPath
    }, agent.Calls.ToArray());

    private static Wire.RoutingSnapshot InitialSnapshot() => new()
    {
        Assignments = new Wire.RoutingAssignments
        {
            Primary = "fixture-primary",
            PrimaryBackup = "fixture-backup-a",
            PrimaryBackups = { "fixture-backup-a", "fixture-backup-b" },
            Secondary = "fixture-secondary",
            SecondaryBackup = "fixture-secondary-backup",
            SecondaryRedirect = "local",
            LocalRedirect = "primary",
            Tasks =
            {
                { "dispatch", new Wire.TaskModelAssignment { Destination = "primary", Quality = "standard" } },
                { "watchdog", new Wire.TaskModelAssignment { Destination = "local", Quality = "standard" } }
            }
        }
    };

    private static Wire.RoutingAssignments DraftAssignments() => new()
    {
        Primary = "fixture-secondary",
        PrimaryBackup = "fixture-backup-b",
        PrimaryBackups = { "fixture-backup-b", "fixture-backup-a" },
        Secondary = "fixture-primary",
        SecondaryBackup = "fixture-secondary-backup",
        SecondaryRedirect = "primary",
        LocalRedirect = "secondary",
        Tasks =
        {
            { "dispatch", new Wire.TaskModelAssignment { Destination = "secondary", Quality = "premium" } },
            { "watchdog", new Wire.TaskModelAssignment { Destination = "primary", Quality = "standard" } },
            // Project organizer travels as its own sparse route, separate from compaction.
            { "project_organizer", new Wire.TaskModelAssignment { Quality = "standard" } }
        }
    };
}
