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
/// Phase 5 count contract over the real AgentSession transport: a synthetic loopback agent whose
/// listed chats are fewer than the eligible total it reports. Isolated HOME, no real agent or data.
/// </summary>
[Collection("Credential environment")]
public sealed class OrganizerCountWireTests : IDisposable
{
    private readonly IsolatedHome home = new();
    private readonly AgentSessionTests.CredentialEnvironment environment = new(null);
    private string StorePath => Path.Combine(home.Folder.FullName, "nav", "chat-navigation.json");
    private string InvitationPath => Path.Combine(home.Folder.FullName, "nav", OrganizerInvitationStore.FileName);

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

    // Two listed chats, both filed: the loaded list alone would say "nothing unfiled".
    private static CountAgent FiledListAgent() => new()
    {
        Listed = [Chat("a"), Chat("b")],
        Memberships = { ["a"] = "p1", ["b"] = "p1" },
    };

    private static Wire.Conversation Chat(string id) =>
        new() { Id = id, Title = id, ProjectDir = "/work/" + id, LastTurnAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };

    [Fact]
    public async Task AgentSessionImplementsTheCountContract()
    {
        await using var agent = await FiledListAgent().StartAsync();
        agent.Counts = new() { Revision = 1, UnfiledChats = 7, ArchivedUnfiledChats = 2, Truncated = true };
        using var session = await AgentSession.AttachAsync(agent.Address, default);
        Assert.IsAssignableFrom<IOrganizerCountSession>(session);
        Assert.Equal(new OrganizerCounts(7, 2, true), await session.GetOrganizerCountsAsync(default));
        Assert.Contains("/agent.Agent/GetOrganizerCounts", agent.Paths);
    }

    [Fact]
    public async Task WholeHistoryCountsInviteWhenTheLoadedListShowsNone()
    {
        await using var agent = await FiledListAgent().StartAsync();
        agent.Counts = new() { Revision = 1, UnfiledChats = 340, ArchivedUnfiledChats = 5, Truncated = true };
        using var session = await AgentSession.AttachAsync(agent.Address, default);
        var vm = await Start(session);
        await WaitAsync(() => vm.ShowOrganizerInvitation);
        Assert.Equal(new OrganizerCounts(340, 5, true), vm.OrganizerCounts);
        Assert.Contains("340 earlier chats are not in a project", vm.OrganizerInvitationText);
        Assert.Contains("5 archived chats are left out", vm.OrganizerInvitationText);
        Assert.Contains("One run covers only part of them", vm.OrganizerInvitationText);
        Assert.False(File.Exists(InvitationPath)); // shown, not answered
    }

    [Fact]
    public async Task UntruncatedCountsSayNothingAboutPartialRuns()
    {
        await using var agent = await FiledListAgent().StartAsync();
        agent.Counts = new() { Revision = 1, UnfiledChats = 3 };
        using var session = await AgentSession.AttachAsync(agent.Address, default);
        var vm = await Start(session);
        await WaitAsync(() => vm.ShowOrganizerInvitation);
        Assert.Contains("3 earlier chats", vm.OrganizerInvitationText);
        Assert.DoesNotContain("One run covers only part", vm.OrganizerInvitationText);
    }

    [Fact]
    public async Task FailedCountWithZeroInTheListDoesNotPersistADismissal()
    {
        await using var agent = await FiledListAgent().StartAsync();
        agent.CountsStatus = StatusCode.Unavailable; // transport trouble: only the partial list is known
        using (var session = await AgentSession.AttachAsync(agent.Address, default))
        {
            var vm = await Start(session);
            await WaitAsync(() => agent.Paths.Contains("/agent.Agent/GetOrganizerCounts"));
            await Task.Delay(200);
            Assert.False(vm.ShowOrganizerInvitation);
            Assert.False(File.Exists(InvitationPath)); // a partial zero never answers it for good
        }

        // Next window, counts work: the whole-history count still invites.
        agent.CountsStatus = StatusCode.OK;
        agent.Counts = new() { Revision = 1, UnfiledChats = 12 };
        using (var session = await AgentSession.AttachAsync(agent.Address, default))
        {
            var vm = await Start(session);
            await WaitAsync(() => vm.ShowOrganizerInvitation);
            Assert.Equal(new OrganizerCounts(12, 0), vm.OrganizerCounts);
        }
    }

    [Fact]
    public async Task AgentZeroIsAuthoritativeAndAnswersTheInvitation()
    {
        await using var agent = await FiledListAgent().StartAsync();
        agent.Counts = new() { Revision = 1, UnfiledChats = 0 };
        using var session = await AgentSession.AttachAsync(agent.Address, default);
        var vm = await Start(session);
        await WaitAsync(() => File.Exists(InvitationPath));
        Assert.False(vm.ShowOrganizerInvitation);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(condition());
    }

    /// <summary>Loopback HTTP/2 agent: ListConversations, GetProjectSnapshot, GetOrganizerCounts; all else UNIMPLEMENTED.</summary>
    private sealed class CountAgent : IAsyncDisposable
    {
        private IHost? host;
        internal string Address { get; private set; } = "";
        internal List<Wire.Conversation> Listed { get; init; } = [];
        internal Dictionary<string, string> Memberships { get; } = new(StringComparer.Ordinal);
        internal Wire.OrganizerCounts Counts { get; set; } = new();
        internal StatusCode CountsStatus { get; set; } = StatusCode.OK;
        private readonly List<string> paths = [];
        internal IReadOnlyList<string> Paths { get { lock (paths) return [.. paths]; } }

        internal async Task<CountAgent> StartAsync()
        {
            host = new HostBuilder().ConfigureWebHost(web => web
                .UseKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2))
                .Configure(app => app.Run(HandleAsync))).Build();
            await host.StartAsync();
            Address = new Uri(host.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Authority;
            return this;
        }

        private async Task HandleAsync(HttpContext context)
        {
            var path = context.Request.Path.Value ?? "";
            lock (paths) paths.Add(path);
            var response = context.Response;
            response.ContentType = "application/grpc";
            using (var sink = new MemoryStream()) await context.Request.Body.CopyToAsync(sink, context.RequestAborted);
            IMessage? reply = path switch
            {
                "/agent.Agent/ListConversations" => new Wire.ListConversationsResponse { Conversations = { Listed } },
                "/agent.Agent/GetProjectSnapshot" => Snapshot(),
                "/agent.Agent/GetOrganizerCounts" when CountsStatus == StatusCode.OK => Counts,
                _ => null
            };
            if (reply == null)
            {
                var status = path == "/agent.Agent/GetOrganizerCounts" ? CountsStatus : StatusCode.Unimplemented;
                response.Headers["grpc-status"] = ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture);
                return;
            }
            await LoopbackAgent.WriteMessageAsync(response, reply, context.RequestAborted);
            response.AppendTrailer("grpc-status", "0");
        }

        private Wire.ProjectSnapshot Snapshot()
        {
            var snapshot = new Wire.ProjectSnapshot { Revision = 1 };
            snapshot.Projects.Add(new Wire.ProjectSummary { Id = "p1", Name = "Alpha", MemberCount = Memberships.Count });
            foreach (var (c, p) in Memberships) snapshot.Memberships.Add(new Wire.ProjectMembership { ConversationId = c, ProjectId = p });
            return snapshot;
        }

        public async ValueTask DisposeAsync()
        {
            if (host == null) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await host.StopAsync(timeout.Token); } finally { host.Dispose(); }
        }
    }
}
