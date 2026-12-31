using System.Net;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

/// <summary>
/// Phase 5 organizer contract over the real AgentSession transport: Analyze then Apply reach a
/// synthetic loopback agent as AnalyzeProjectOrganization and ApplyOrganizerReview, by the review's
/// own references, and never fall back to a manual MutateProjects batch. Isolated HOME, synthetic data.
/// </summary>
[Collection("Credential environment")]
public sealed class OrganizerApplyWireTests : IDisposable
{
    private const string AnalyzePath = "/agent.Agent/AnalyzeProjectOrganization";
    private const string ApplyPath = "/agent.Agent/ApplyOrganizerReview";
    private const string MutatePath = "/agent.Agent/MutateProjects";

    private readonly IsolatedHome home = new();
    private readonly AgentSessionTests.CredentialEnvironment environment = new(null);
    private string StorePath => Path.Combine(home.Folder.FullName, "nav", "chat-navigation.json");

    public void Dispose()
    {
        environment.Dispose();
        home.Dispose();
    }

    private async Task<WorkspaceViewModel> Start(AgentSession session)
    {
        var vm = new WorkspaceViewModel { LateTitleDelays = [] };
        await vm.ConfigureNavigationAsync("agent", new ChatNavigation(StorePath));
        await vm.LoadAsync(session, "fixture", default);
        await vm.HistoryLoaded;
        await vm.RefreshProjectsAsync();
        return vm;
    }

    private static async Task<WorkspaceViewModel> Confirmed(WorkspaceViewModel vm)
    {
        Assert.True(vm.OpenProjectOrganizer());
        Assert.True(await vm.AnalyzeProjectsAsync());
        Assert.Equal(OrganizerStep.Review, vm.OrganizerStep);
        Assert.True(vm.OrganizerContinue());
        Assert.Equal(OrganizerStep.Confirm, vm.OrganizerStep);
        return vm;
    }

    [Fact]
    public async Task ProductionAgentSessionImplementsTheOrganizerContracts()
    {
        await using var agent = await new OrganizerAgent().StartAsync();
        using var session = await AgentSession.AttachAsync(agent.Address, default);
        Assert.IsAssignableFrom<IProjectOrganizerSession>(session);
        Assert.IsAssignableFrom<IOrganizerApplySession>(session);
        var vm = await Start(session);
        Assert.True(vm.CanUseProjectOrganizer);
    }

    [Fact]
    public async Task ApplySendsTheReviewedReferencesThroughApplyOrganizerReview()
    {
        await using var agent = await new OrganizerAgent().StartAsync();
        using var session = await AgentSession.AttachAsync(agent.Address, default);
        var vm = await Confirmed(await Start(session));

        // Scope flags go out exactly as chosen (defaults: suggest + match, no archived, no recaps).
        var analyze = Assert.Single(agent.Analyses);
        Assert.True(analyze.SuggestNewProjects);
        Assert.True(analyze.MatchExistingProjects);
        Assert.False(analyze.IncludeArchived);
        Assert.False(analyze.IncludeRecaps);

        Assert.Equal(ProjectOutcome.Applied, await vm.ApplyProjectOrganizerAsync());
        var apply = Assert.Single(agent.Applies);
        Assert.Equal("or_1", apply.ReviewId);
        Assert.False(string.IsNullOrEmpty(apply.ActionId));
        var newProject = Assert.Single(apply.NewProjects);
        Assert.Equal("Beta", newProject.Name);
        Assert.Collection(apply.Assignments.OrderBy(a => a.ChatRef, StringComparer.Ordinal),
            a => { Assert.Equal("c1", a.ChatRef); Assert.Equal("r1", a.ProjectRef); Assert.Equal("", a.NewProjectKey); },
            a => { Assert.Equal("c2", a.ChatRef); Assert.Equal("", a.ProjectRef); Assert.Equal(newProject.Key, a.NewProjectKey); });
        // Review-local references only: raw conversation/project ids never travel on Apply.
        Assert.DoesNotContain(apply.Assignments, a => a.ChatRef is "a" or "b" || a.ProjectRef == "p1");
        Assert.DoesNotContain(MutatePath, agent.Paths);
        Assert.Equal(OrganizerStep.Closed, vm.OrganizerStep);
    }

    [Fact]
    public async Task LostAnswerRetriesTheSameActionWithoutAManualBatch()
    {
        await using var agent = await new OrganizerAgent { ApplyStatuses = { StatusCode.Unavailable } }.StartAsync();
        using var session = await AgentSession.AttachAsync(agent.Address, default);
        var vm = await Confirmed(await Start(session));

        Assert.Equal(ProjectOutcome.Unconfirmed, await vm.ApplyProjectOrganizerAsync());
        Assert.True(vm.OrganizerApplyPending);
        Assert.Equal(OrganizerStep.Confirm, vm.OrganizerStep);
        Assert.Equal(ProjectOutcome.Applied, await vm.ApplyProjectOrganizerAsync());

        var applies = agent.Applies;
        Assert.Equal(2, applies.Count);
        Assert.Equal(applies[0], applies[1]); // identical request, same action id: stable replay
        Assert.DoesNotContain(MutatePath, agent.Paths);
    }

    [Fact]
    public async Task ExpiredReviewIsNotSent()
    {
        await using var agent = await new OrganizerAgent { ExpiresAt = DateTimeOffset.UtcNow.AddMilliseconds(300) }.StartAsync();
        using var session = await AgentSession.AttachAsync(agent.Address, default);
        var vm = await Confirmed(await Start(session));
        await Task.Delay(400);

        Assert.Equal(ProjectOutcome.Stale, await vm.ApplyProjectOrganizerAsync());
        Assert.Equal(WorkspaceViewModel.OrganizerExpired, vm.OrganizerMessage);
        Assert.Empty(agent.Applies);
        Assert.DoesNotContain(MutatePath, agent.Paths);
    }

    [Fact]
    public async Task AgentRefusalWritesNothingAndAsksForAFreshAnalysis()
    {
        await using var agent = await new OrganizerAgent { ApplyStatuses = { StatusCode.FailedPrecondition } }.StartAsync();
        using var session = await AgentSession.AttachAsync(agent.Address, default);
        var vm = await Confirmed(await Start(session));

        Assert.Equal(ProjectOutcome.Stale, await vm.ApplyProjectOrganizerAsync());
        Assert.Equal(OrganizerStep.Review, vm.OrganizerStep);
        Assert.Equal(WorkspaceViewModel.OrganizerExpired, vm.OrganizerMessage);
        Assert.False(vm.OrganizerApplyPending);
        Assert.NotNull(vm.OrganizerReview); // edits stay visible
        Assert.Single(agent.Applies);
        Assert.DoesNotContain(MutatePath, agent.Paths);
    }

    [Fact]
    public async Task CancelledAnalysisAppliesNothing()
    {
        await using var agent = await new OrganizerAgent { HangAnalysis = true }.StartAsync();
        using var session = await AgentSession.AttachAsync(agent.Address, default);
        var vm = await Start(session);
        Assert.True(vm.OpenProjectOrganizer());
        var run = vm.AnalyzeProjectsAsync();
        await WaitAsync(() => agent.Paths.Contains(AnalyzePath) && vm.OrganizerStep == OrganizerStep.Analyzing);
        vm.CancelOrganizerAnalysis();
        Assert.False(await run);
        Assert.Equal(OrganizerStep.Scope, vm.OrganizerStep);
        Assert.Equal(WorkspaceViewModel.OrganizerCancelled, vm.OrganizerMessage);
        await WaitAsync(() => agent.AnalysisCancelled.Task.IsCompleted); // the RPC itself was cancelled
        Assert.DoesNotContain(ApplyPath, agent.Paths);
        Assert.DoesNotContain(MutatePath, agent.Paths);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(condition());
    }

    /// <summary>Loopback HTTP/2 agent: two unfiled chats, one project, a scripted organizer review.</summary>
    private sealed class OrganizerAgent : IAsyncDisposable
    {
        private IHost? host;
        private readonly object gate = new();
        private readonly List<string> paths = [];
        private readonly List<Wire.AnalyzeProjectOrganizationRequest> analyses = [];
        private readonly List<Wire.ApplyOrganizerReviewRequest> applies = [];
        private bool applied;
        internal string Address { get; private set; } = "";
        internal DateTimeOffset ExpiresAt { get; init; } = DateTimeOffset.UtcNow.AddMinutes(10);
        internal bool HangAnalysis { get; init; }
        internal TaskCompletionSource AnalysisCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Statuses for successive Apply calls; OK once exhausted.</summary>
        internal List<StatusCode> ApplyStatuses { get; } = [];
        internal IReadOnlyList<string> Paths { get { lock (gate) return [.. paths]; } }
        internal IReadOnlyList<Wire.AnalyzeProjectOrganizationRequest> Analyses { get { lock (gate) return [.. analyses]; } }
        internal IReadOnlyList<Wire.ApplyOrganizerReviewRequest> Applies { get { lock (gate) return [.. applies]; } }

        internal async Task<OrganizerAgent> StartAsync()
        {
            host = new HostBuilder().ConfigureWebHost(web => web
                .UseKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2))
                .Configure(app => app.Run(HandleAsync))).Build();
            await host.StartAsync();
            Address = new Uri(host.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Authority;
            return this;
        }

        private static async Task<T> ReadAsync<T>(HttpRequest request, MessageParser<T> parser, CancellationToken token) where T : IMessage<T>
        {
            using var sink = new MemoryStream();
            await request.Body.CopyToAsync(sink, token);
            var bytes = sink.ToArray();
            return bytes.Length < 5 ? parser.ParseFrom([]) : parser.ParseFrom(bytes, 5, bytes.Length - 5);
        }

        private async Task HandleAsync(HttpContext context)
        {
            var path = context.Request.Path.Value ?? "";
            lock (gate) paths.Add(path);
            var response = context.Response;
            response.ContentType = "application/grpc";
            var token = context.RequestAborted;
            IMessage? reply = null;
            var status = StatusCode.OK;
            switch (path)
            {
                case "/agent.Agent/ListConversations":
                    await ReadAsync(context.Request, Wire.ListConversationsRequest.Parser, token);
                    reply = new Wire.ListConversationsResponse { Conversations = { Chat("a"), Chat("b") } };
                    break;
                case "/agent.Agent/GetProjectSnapshot":
                    await ReadAsync(context.Request, Wire.GetProjectSnapshotRequest.Parser, token);
                    lock (gate) reply = Snapshot(applied);
                    break;
                case AnalyzePath:
                    var analyze = await ReadAsync(context.Request, Wire.AnalyzeProjectOrganizationRequest.Parser, token);
                    lock (gate) analyses.Add(analyze);
                    if (HangAnalysis)
                    {
                        try { await Task.Delay(Timeout.Infinite, token); }
                        catch (OperationCanceledException) { AnalysisCancelled.TrySetResult(); }
                        return;
                    }
                    reply = Review(analyze);
                    break;
                case ApplyPath:
                    var apply = await ReadAsync(context.Request, Wire.ApplyOrganizerReviewRequest.Parser, token);
                    lock (gate)
                    {
                        applies.Add(apply);
                        status = ApplyStatuses.Count >= applies.Count ? ApplyStatuses[applies.Count - 1] : StatusCode.OK;
                        // A lost answer still landed on the agent; the retry is a replay.
                        if (status is StatusCode.OK) applied = true; // a lost call never reached the store
                        if (status == StatusCode.OK)
                            reply = new Wire.ProjectMutationResponse
                            {
                                Result = new() { ActionId = apply.ActionId, Kind = "batch", Label = "Undo organize", Seq = 1, Revision = 2,
                                    Replayed = applies.Count > 1 },
                                Snapshot = Snapshot(true, apply.ActionId),
                            };
                    }
                    break;
                default:
                    status = StatusCode.Unimplemented;
                    break;
            }
            if (reply == null)
            {
                response.Headers["grpc-status"] = ((int)(status == StatusCode.OK ? StatusCode.Internal : status))
                    .ToString(System.Globalization.CultureInfo.InvariantCulture);
                return;
            }
            await LoopbackAgent.WriteMessageAsync(response, reply, token);
            response.AppendTrailer("grpc-status", "0");
        }

        private static Wire.Conversation Chat(string id) =>
            new() { Id = id, Title = "Chat " + id, ProjectDir = "/work/" + id, LastTurnAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };

        private Wire.ProjectSnapshot Snapshot(bool afterApply, string? actionId = null)
        {
            var snapshot = new Wire.ProjectSnapshot { Revision = afterApply ? 2 : 1 };
            snapshot.Projects.Add(new Wire.ProjectSummary { Id = "p1", Name = "Alpha", MemberCount = afterApply ? 1 : 0 });
            if (afterApply)
            {
                snapshot.Projects.Add(new Wire.ProjectSummary { Id = "p2", Name = "Beta", MemberCount = 1 });
                snapshot.Memberships.Add(new Wire.ProjectMembership { ConversationId = "a", ProjectId = "p1" });
                snapshot.Memberships.Add(new Wire.ProjectMembership { ConversationId = "b", ProjectId = "p2" });
                lock (gate) actionId ??= applies.LastOrDefault()?.ActionId;
                snapshot.NextUndo = new Wire.ProjectUndoStep { ActionId = actionId ?? "", Kind = "batch", Label = "Undo organize", Seq = 1 };
            }
            return snapshot;
        }

        private Wire.OrganizerReview Review(Wire.AnalyzeProjectOrganizationRequest request) => new()
        {
            ReviewId = "or_1", ExpiresAtUnixMs = ExpiresAt.ToUnixTimeMilliseconds(), Revision = 1,
            SuggestNewProjects = request.SuggestNewProjects, MatchExistingProjects = request.MatchExistingProjects,
            IncludeArchived = request.IncludeArchived, IncludeRecaps = request.IncludeRecaps,
            Candidates =
            {
                new Wire.OrganizerCandidate { Ref = "c1", ConversationId = "a", Title = "Chat a", Folder = "a" },
                new Wire.OrganizerCandidate { Ref = "c2", ConversationId = "b", Title = "Chat b", Folder = "b" },
            },
            Projects = { new Wire.OrganizerProject { Ref = "r1", ProjectId = "p1", Name = "Alpha" } },
            ExistingGroups = { new Wire.OrganizerExistingGroup { ProjectRef = "r1", ChatRefs = { "c1" } } },
            NewGroups = { new Wire.OrganizerNewGroup { Label = "Beta", ChatRefs = { "c2" } } },
        };

        public async ValueTask DisposeAsync()
        {
            if (host == null) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await host.StopAsync(timeout.Token); } finally { host.Dispose(); }
        }
    }
}
