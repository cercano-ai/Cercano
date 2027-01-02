using System.Net;
using System.Runtime.CompilerServices;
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
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

/// <summary>
/// Synthetic project store mirroring the agent.proto contract: one revision, ABORTED on a
/// stale expected_revision, replay by action_id, one chronological Undo history.
/// No real agent, files or credentials are involved.
/// </summary>
internal sealed class FakeProjectStore
{
    private sealed record Project(string Id, string Name, string DefaultDir);
    private sealed record Step(string ActionId, string Kind, string Label, long Seq, Action Inverse, Func<string?> Conflict);

    private readonly object gate = new();
    private readonly Dictionary<string, Project> projects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> membership = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IMessage> replies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IMessage> requests = new(StringComparer.Ordinal);
    private readonly List<Step> history = [];
    private long revision;
    private long seq;
    private int nextId;

    internal Dictionary<string, string> ChatDirs { get; } = new(StringComparer.Ordinal);
    internal List<string> AppliedActions { get; } = [];
    internal int Applies => AppliedActions.Count;

    internal long Revision { get { lock (gate) return revision; } }

    internal string AddProject(string name, string dir = "")
    {
        lock (gate)
        {
            var id = "p" + ++nextId;
            projects[id] = new(id, name, dir);
            revision++;
            return id;
        }
    }

    /// <summary>A change made by another client (bumps the revision; not in this client's view).</summary>
    internal void ExternalMove(string conversation, string? project)
    {
        lock (gate)
        {
            if (string.IsNullOrEmpty(project)) membership.Remove(conversation);
            else membership[conversation] = project;
            revision++;
        }
    }

    internal Wire.ProjectSnapshot Snapshot()
    {
        lock (gate)
        {
            var snapshot = new Wire.ProjectSnapshot { Revision = revision };
            foreach (var p in projects.Values.OrderBy(p => p.Id, StringComparer.Ordinal))
                snapshot.Projects.Add(new Wire.ProjectSummary
                {
                    Id = p.Id, Name = p.Name, DefaultDir = p.DefaultDir,
                    MemberCount = membership.Values.Count(v => v == p.Id)
                });
            foreach (var (c, p) in membership.OrderBy(m => m.Key, StringComparer.Ordinal))
                snapshot.Memberships.Add(new Wire.ProjectMembership { ConversationId = c, ProjectId = p });
            if (history.LastOrDefault() is { } top)
                snapshot.NextUndo = new Wire.ProjectUndoStep { ActionId = top.ActionId, Kind = top.Kind, Label = top.Label, Seq = top.Seq };
            return snapshot;
        }
    }

    private bool Replay<T>(string actionId, IMessage request, out T reply) where T : class, IMessage
    {
        reply = null!;
        if (!replies.TryGetValue(actionId, out var stored)) return false;
        if (!requests[actionId].Equals(request)) throw new RpcException(new(StatusCode.InvalidArgument, "action id reused"));
        reply = (T)stored;
        return true;
    }

    internal Wire.ProjectMutationResponse Mutate(Wire.ProjectMutationRequest request)
    {
        lock (gate)
        {
            if (Replay<Wire.ProjectMutationResponse>(request.ActionId, request, out var stored))
            {
                var replayed = stored.Clone();
                replayed.Result.Replayed = true;
                replayed.Snapshot = Snapshot();
                return replayed;
            }
            if (request.ExpectedRevision != revision) throw new RpcException(new(StatusCode.Aborted, "stale revision"));
            Action inverse; string kind, label; string projectId = "";
            switch (request.ChangeCase)
            {
                case Wire.ProjectMutationRequest.ChangeOneofCase.Create:
                    projectId = "p" + ++nextId;
                    var created = new Project(projectId, request.Create.Name, request.Create.DefaultDir);
                    projects[projectId] = created;
                    (kind, label) = ("create", $"Undo create “{created.Name}”");
                    inverse = () => projects.Remove(created.Id);
                    break;
                case Wire.ProjectMutationRequest.ChangeOneofCase.Rename:
                    var old = projects.GetValueOrDefault(request.Rename.ProjectId) ?? throw NotFound();
                    projects[old.Id] = old with { Name = request.Rename.Name };
                    (kind, label, projectId) = ("rename", $"Undo rename “{old.Name}”", old.Id);
                    inverse = () => projects[old.Id] = projects[old.Id] with { Name = old.Name };
                    break;
                case Wire.ProjectMutationRequest.ChangeOneofCase.Move:
                    var chat = request.Move.ConversationId;
                    var to = request.Move.ProjectId;
                    if (to.Length != 0 && !projects.ContainsKey(to)) throw NotFound();
                    var from = membership.GetValueOrDefault(chat);
                    if ((from ?? "") == to) return NoOp(request);
                    Place(chat, to);
                    (kind, label) = ("move", "Undo move chat");
                    inverse = () => Place(chat, from ?? "");
                    break;
                case Wire.ProjectMutationRequest.ChangeOneofCase.Delete:
                    var gone = projects.GetValueOrDefault(request.Delete.ProjectId) ?? throw NotFound();
                    var members = membership.Where(m => m.Value == gone.Id).Select(m => m.Key).ToArray();
                    projects.Remove(gone.Id);
                    foreach (var m in members) membership.Remove(m); // chats return to Unfiled, never deleted
                    (kind, label, projectId) = ("delete", $"Undo delete “{gone.Name}”", gone.Id);
                    inverse = () => { projects[gone.Id] = gone; foreach (var m in members) membership[m] = gone.Id; };
                    break;
                default:
                    throw new RpcException(new(StatusCode.InvalidArgument, "unsupported change"));
            }
            var response = Record(request.ActionId, request, kind, label, projectId, inverse);
            return response;
        }
    }

    private void Place(string chat, string project)
    {
        if (project.Length == 0) membership.Remove(chat);
        else membership[chat] = project;
    }

    private static RpcException NotFound() => new(new(StatusCode.NotFound, "no such project"));

    private Wire.ProjectMutationResponse NoOp(Wire.ProjectMutationRequest request)
    {
        var reply = new Wire.ProjectMutationResponse
        {
            Result = new() { ActionId = request.ActionId, Kind = "move", NoOp = true, Revision = revision },
            Snapshot = Snapshot()
        };
        replies[request.ActionId] = reply;
        requests[request.ActionId] = request.Clone();
        return reply;
    }

    private Wire.ProjectMutationResponse Record(string actionId, IMessage request, string kind, string label,
        string projectId, Action inverse)
    {
        revision++;
        var step = new Step(actionId, kind, label, ++seq, inverse, () => null);
        history.Add(step);
        AppliedActions.Add(actionId);
        var reply = new Wire.ProjectMutationResponse
        {
            Result = new() { ActionId = actionId, Kind = kind, Label = label, Seq = step.Seq, Revision = revision, ProjectId = projectId },
            Snapshot = Snapshot()
        };
        replies[actionId] = reply;
        requests[actionId] = request; // callers pass a private copy
        return reply;
    }

    /// <summary>When set, the next Undo is refused with these reasons (nothing changes).</summary>
    internal string[]? RefuseUndo { get; set; }

    internal Wire.ProjectMutationResponse Undo(Wire.UndoProjectActionRequest request)
    {
        lock (gate)
        {
            if (Replay<Wire.ProjectMutationResponse>(request.ActionId, request, out var stored))
                return stored.Clone();
            if (history.LastOrDefault() is not { } top || top.ActionId != request.TargetActionId)
                throw new RpcException(new(StatusCode.FailedPrecondition, "not the newest action"));
            if (RefuseUndo is { } reasons)
            {
                RefuseUndo = null;
                return new Wire.ProjectMutationResponse { Snapshot = Snapshot(), UndoConflictReasons = { reasons } };
            }
            history.RemoveAt(history.Count - 1);
            top.Inverse();
            revision++;
            AppliedActions.Add(request.ActionId);
            var reply = new Wire.ProjectMutationResponse
            {
                Result = new() { ActionId = request.ActionId, Kind = "undo", Revision = revision, UndoneActionId = top.ActionId },
                Snapshot = Snapshot()
            };
            replies[request.ActionId] = reply;
            requests[request.ActionId] = request.Clone();
            return reply;
        }
    }

    internal Wire.CreateProjectChatResponse CreateChat(Wire.CreateProjectChatRequest request)
    {
        lock (gate)
        {
            if (Replay<Wire.CreateProjectChatResponse>(request.ActionId, request, out var stored))
            {
                var replayed = stored.Clone();
                replayed.Result.Replayed = true;
                return replayed;
            }
            if (request.ExpectedRevision != revision) throw new RpcException(new(StatusCode.Aborted, "stale revision"));
            var project = projects.GetValueOrDefault(request.ProjectId) ?? throw NotFound();
            var dir = request.WorkDir.Length != 0 ? request.WorkDir : project.DefaultDir;
            if (!Path.IsPathFullyQualified(dir) || ChatDirs.ContainsKey(request.ConversationId))
                throw new RpcException(new(StatusCode.InvalidArgument, "bad chat"));
            ChatDirs[request.ConversationId] = dir;
            membership[request.ConversationId] = project.Id;
            var chat = request.ConversationId;
            var mutation = Record(request.ActionId, request, "create_chat", "Undo new chat", project.Id,
                () => membership.Remove(chat)); // the chat row itself is never deleted
            var reply = new Wire.CreateProjectChatResponse
            {
                ConversationId = chat, WorkDir = dir, Result = mutation.Result, Snapshot = mutation.Snapshot
            };
            replies[request.ActionId] = reply;
            return reply;
        }
    }
}

/// <summary>In-process gRPC agent over loopback HTTP/2 for project RPCs only.</summary>
internal sealed class ProjectFakeAgent : IAsyncDisposable
{
    private readonly IHost host;
    internal FakeProjectStore Store { get; } = new();
    internal string Address { get; private set; } = "";
    /// <summary>Emulates an agent without project RPCs (UNIMPLEMENTED for each).</summary>
    internal bool Older { get; init; }
    /// <summary>Apply the next mutation, then reset the stream so the answer is lost.</summary>
    internal int DropNextAnswers;
    internal List<(string Path, IMessage Request)> Calls { get; } = [];

    private ProjectFakeAgent()
    {
        host = new HostBuilder().ConfigureWebHost(web => web
            .UseKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2))
            .Configure(app => app.Run(HandleAsync))).Build();
    }

    internal static async Task<ProjectFakeAgent> StartAsync(bool older, CancellationToken token)
    {
        var agent = new ProjectFakeAgent { Older = older };
        await agent.host.StartAsync(token);
        agent.Address = new Uri(agent.host.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Authority;
        return agent;
    }

    private async Task HandleAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";
        var token = context.RequestAborted;
        var response = context.Response;
        response.ContentType = "application/grpc";
        IMessage? request = path switch
        {
            "/agent.Agent/GetProjectSnapshot" => await Read(Wire.GetProjectSnapshotRequest.Parser),
            "/agent.Agent/MutateProjects" => await Read(Wire.ProjectMutationRequest.Parser),
            "/agent.Agent/UndoProjectAction" => await Read(Wire.UndoProjectActionRequest.Parser),
            "/agent.Agent/CreateProjectChat" => await Read(Wire.CreateProjectChatRequest.Parser),
            _ => null
        };
        lock (Calls) Calls.Add((path, request!));
        if (request == null || Older)
        {
            response.Headers["grpc-status"] = "12";
            return;
        }
        IMessage reply;
        try
        {
            reply = request switch
            {
                Wire.GetProjectSnapshotRequest => Store.Snapshot(),
                Wire.ProjectMutationRequest m => Store.Mutate(m),
                Wire.UndoProjectActionRequest u => Store.Undo(u),
                Wire.CreateProjectChatRequest c => Store.CreateChat(c),
                _ => throw new InvalidOperationException()
            };
        }
        catch (RpcException error)
        {
            response.Headers["grpc-status"] = ((int)error.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return;
        }
        if (request is not Wire.GetProjectSnapshotRequest && DropNextAnswers > 0)
        {
            DropNextAnswers--;
            context.Abort(); // applied, but the client never hears back
            return;
        }
        await LoopbackAgent.WriteMessageAsync(response, reply, token);
        response.AppendTrailer("grpc-status", "0");

        async Task<IMessage> Read<T>(MessageParser<T> parser) where T : IMessage<T>
        {
            using var buffer = new MemoryStream();
            await context.Request.Body.CopyToAsync(buffer, token);
            return parser.ParseFrom(buffer.ToArray().AsSpan(5));
        }
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await host.StopAsync(timeout.Token); } finally { host.Dispose(); }
    }
}

/// <summary>In-process workspace session backed by the fake store, with scriptable streaming turns.</summary>
internal sealed class ProjectWorkspaceSession(FakeProjectStore store) : IAgentSession, IWorkspaceTurnSession, IProjectSession
{
    private readonly TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal List<string> Sent { get; } = [];
    internal List<string> WorkDirs { get; } = [];
    internal bool Older { get; init; }
    /// <summary>Apply, then lose the answer (the call fails as transport loss).</summary>
    internal int DropNextAnswers { get; set; }
    /// <summary>When set, calls wait on this gate before answering.</summary>
    internal TaskCompletionSource? Hold { get; set; }
    internal IReadOnlyList<ChatSummary> Chats { get; set; } = [];
    public string? PinnedConversation { get; init; } = "mine";
    public string? ProjectStore { get; init; }

    internal void FinishTurn() => finish.TrySetResult();

    private async Task<T> Call<T>(Func<T> apply, bool mutation)
    {
        await Task.Yield();
        if (Older) throw new RpcException(new(StatusCode.Unimplemented, ""));
        if (Hold is { } hold) await hold.Task;
        var reply = apply();
        if (mutation && DropNextAnswers > 0)
        {
            DropNextAnswers--;
            throw new RpcException(new(StatusCode.Unavailable, "connection reset"));
        }
        return reply;
    }

    public Task<Wire.ProjectSnapshot> GetProjectSnapshotAsync(CancellationToken token) => Call(store.Snapshot, false);
    public Task<Wire.ProjectMutationResponse> MutateProjectsAsync(Wire.ProjectMutationRequest request, CancellationToken token) =>
        Call(() => store.Mutate(request.Clone()), true);
    public Task<Wire.ProjectMutationResponse> UndoProjectActionAsync(Wire.UndoProjectActionRequest request, CancellationToken token) =>
        Call(() => store.Undo(request.Clone()), true);
    public Task<Wire.CreateProjectChatResponse> CreateProjectChatAsync(Wire.CreateProjectChatRequest request, CancellationToken token) =>
        Call(() => store.CreateChat(request.Clone()), true);

    public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult(Chats);
    public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
    {
        await Task.Yield();
        yield break;
    }
    public IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text,
        IReadOnlyList<Wire.InlineImage> images, string devWorkDir, CancellationToken token) { WorkDirs.Add(devWorkDir); return Run(text, token); }
    public IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text,
        IReadOnlyList<Wire.InlineImage> images, CancellationToken token) => Run(text, token);
    public IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) => Run(text, token);

    private async IAsyncEnumerable<Wire.StreamProcessResponse> Run(string text, [EnumeratorCancellation] CancellationToken token)
    {
        Sent.Add(text);
        Started.TrySetResult();
        yield return new() { TokenDelta = new() { Content = "partial " + text } };
        await finish.Task.WaitAsync(token);
        yield return new() { FinalResponse = new() { Output = "done " + text } };
    }

    public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
    public void Dispose() { }
}

/// <summary>Points HOME (and USERPROFILE) at a throwaway folder for the test's duration.</summary>
internal sealed class IsolatedHome : IDisposable
{
    private readonly string? home = Environment.GetEnvironmentVariable("HOME");
    private readonly string? profile = Environment.GetEnvironmentVariable("USERPROFILE");
    internal DirectoryInfo Folder { get; } = Directory.CreateTempSubdirectory("cercano-project-home-");

    internal IsolatedHome()
    {
        Environment.SetEnvironmentVariable("HOME", Folder.FullName);
        Environment.SetEnvironmentVariable("USERPROFILE", Folder.FullName);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOME", home);
        Environment.SetEnvironmentVariable("USERPROFILE", profile);
        try { Folder.Delete(recursive: true); } catch (IOException) { }
    }
}
