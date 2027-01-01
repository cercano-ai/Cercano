using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Threading.Channels;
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
using static Microsoft.AspNetCore.Http.StatusCodes;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

internal sealed class LoopbackAgent : IAsyncDisposable
{
    internal const string ListPath = "/agent.Agent/ListConversations";
    internal const string GetConversationPath = "/agent.Agent/GetConversation";
    internal ConcurrentQueue<string> ConversationReads { get; } = new();
    internal ConcurrentQueue<Wire.DecideToolPromptRequest> Decisions { get; } = new();
    internal const string NewChatPath = "/agent.Agent/ExecuteInNewChat";
    internal ConcurrentQueue<Wire.ExecuteInNewChatRequest> NewChatRequests { get; } = new();
    // Null emulates an older agent without this RPC.
    internal Wire.ExecuteInNewChatResponse? NewChatReply { get; set; }
    internal const string SetKeyPath = "/agent.Agent/SetCloudProfileKey";
    internal const string PolicyPath = "/agent.Agent/GetCredentialPolicy";
    internal const string IdentityPath = "/agent.Agent/GetDevelopmentHostIdentity";
    internal const string RetainedPath = "/agent.Agent/CheckRetainedSession";
    internal const string AcquirePath = "/agent.Agent/LifecycleAcquire";
    internal const string ReleasePath = "/agent.Agent/LifecycleRelease";
    internal TaskCompletionSource Revoke { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal const string OwnerAttach = "/agent.Agent/AttachConversation";
    internal const string OwnerSend = "/agent.Agent/StreamProcessRequest";
    internal ConcurrentQueue<Wire.ProcessRequestRequest> OwnerSendRequests { get; } = new();
    internal ConcurrentQueue<IReadOnlyDictionary<string, string>> OwnerSendHeaders { get; } = new();
    internal ConcurrentQueue<string> Terminals { get; } = new();
    internal const string ObservePath = "/agent.Agent/ObserveReply";
    internal const string LifetimeHeader = "cercano-viewer-lifetime";
    internal const string CreateMcpPath = "/agent.Agent/CreateMcpServer";
    internal const string ListMcpPath = "/agent.Agent/ListMcpServers";
    private const string AddMcpPath = "/agent.Agent/AddMcpServer";
    internal const string RemoveMcpRegistrationPath = "/agent.Agent/RemoveMcpRegistration";
    internal const string RestartMcpRegistrationPath = "/agent.Agent/RestartMcpRegistration";
    internal const string SetMcpEnabledPath = "/agent.Agent/SetMcpRegistrationEnabled";
    private const string RemoveMcpPath = "/agent.Agent/RemoveMcpServer";
    private const string RestartMcpPath = "/agent.Agent/RestartMcpServer";
    internal const string GetCloudProvidersPath = "/agent.Agent/GetCloudProviders";
    internal const string CompareAndUpdateRoutingPath = "/agent.Agent/CompareAndUpdateRouting";
    private const string UpdateRoutingAssignmentsPath = "/agent.Agent/UpdateRoutingAssignments";
    internal const string GetOpenRuntimeStatusPath = "/agent.Agent/GetOpenRuntimeStatus";
    internal const string SubscribeEventsPath = "/agent.Agent/SubscribeEvents";
    internal const string ProposePath = "/agent.Agent/ProposeContextEdit";
    internal const string DeleteTurnsPath = "/agent.Agent/DeleteConversationTurns";
    internal ConcurrentQueue<Wire.GetOpenRuntimeStatusRequest> RuntimeStatusRequests { get; } = new();

    internal sealed record ObserveReply(string? Lifetime, StatusCode Status,
        params Wire.StreamProcessResponse[] Messages);
    internal sealed record ViewerScript(Wire.GetDevelopmentHostIdentityResponse Identity,
        params ObserveReply[] Replies)
    {
        internal FreshScript? Fresh { get; init; }
    }
    internal sealed record FreshScript(string Epoch, StatusCode AcquireStatus = StatusCode.OK,
        bool WrongIdentity = false, bool Stale = false);
    internal sealed record LifecycleCall(Wire.LifecycleControlRequest Request, IReadOnlyDictionary<string, string> Headers);
    internal ConcurrentQueue<LifecycleCall> AcquireCalls { get; } = new();
    internal ConcurrentQueue<LifecycleCall> ReleaseCalls { get; } = new();

    private readonly IHost host;
    private int observeCount;
    private int runtimeSubscriptionCount;

    internal string Address { get; private set; } = "";
    internal ConcurrentQueue<string> Calls { get; } = new();
    internal ConcurrentQueue<(string ConnectionId, string Token)> ViewerCalls { get; } = new();
    internal ConcurrentQueue<Wire.SetCloudProfileKeyRequest> KeyRequests { get; } = new();
    internal ConcurrentQueue<Wire.CheckRetainedSessionRequest> RetainedRequests { get; } = new();
    internal ConcurrentQueue<(Wire.AttachConversationRequest Request, string? Lifetime)> ObserveRequests { get; } = new();

    internal sealed record ContextEditScript(Wire.ProposeContextEditResponse? Propose = null,
        Wire.DeleteConversationTurnsResponse? Delete = null,
        StatusCode ProposeStatus = StatusCode.OK, StatusCode DeleteStatus = StatusCode.OK, bool Hang = false);
    internal ConcurrentQueue<Wire.ProposeContextEditRequest> ProposeRequests { get; } = new();
    internal ConcurrentQueue<Wire.DeleteConversationTurnsRequest> DeleteTurnsRequests { get; } = new();
    internal ConcurrentQueue<string> ProposeTimeouts { get; } = new();
    internal ConcurrentQueue<string> DeleteTurnsTimeouts { get; } = new();

    internal sealed record McpScript(StatusCode CreateStatus = StatusCode.OK,
        Wire.ListMcpServersResponse? ListReply = null, StatusCode ChangeStatus = StatusCode.OK);
    internal ConcurrentQueue<Wire.AddMcpServerRequest> CreateMcpRequests { get; } = new();
    internal ConcurrentQueue<Wire.McpRegistrationRequest> ChangeMcpRequests { get; } = new();
    internal ConcurrentQueue<Wire.SetMcpRegistrationEnabledRequest> SetMcpEnabledRequests { get; } = new();

    internal sealed record RoutingScript(Wire.RoutingSnapshot Initial, Wire.RoutingSnapshot? Readback = null,
        StatusCode UpdateStatus = StatusCode.OK, string Warning = "",
        IReadOnlyList<Wire.CloudProvider>? Providers = null);
    internal ConcurrentQueue<Wire.CompareAndUpdateRoutingRequest> RoutingUpdates { get; } = new();
    private int routingReadCount;

    internal sealed record SubagentScript(Wire.SubAgentConversation[] Children,
        Wire.ContextTurn[]? Turns = null, StatusCode ListStatus = StatusCode.OK,
        StatusCode DismissStatus = StatusCode.OK, StatusCode ReopenStatus = StatusCode.OK);
    internal ConcurrentQueue<string> SubagentLists { get; } = new();
    internal ConcurrentQueue<string> SubagentDismissals { get; } = new();
    internal ConcurrentQueue<string> SubagentReopens { get; } = new();
    internal ConcurrentQueue<string> ChildTurnReads { get; } = new();

    // Snapshot per connection; tests push subsequent changes in wire order.
    internal sealed record InputScript(params Wire.InputRequestState[] Frames)
    {
        internal Wire.InputRequestState[]? ReattachFrames { get; init; }
        internal Func<string, Wire.InputRequestState>? SnapshotForConversation { get; init; }
        internal Func<string, Wire.ResumeConversationResponse>? HistoryForConversation { get; init; }
        internal Channel<Wire.InputRequestState>? Changes { get; init; }
        internal Func<HttpResponse, Wire.ProcessRequestRequest, CancellationToken, Task>? Turn { get; init; }
        internal Status TurnStatus { get; init; } = Status.DefaultSuccess;
        internal bool DropTurnTransport { get; init; }
        internal Func<Wire.ResumeConversationResponse>? Resume { get; init; }
        internal Func<Wire.LifecycleControlRequest, Wire.LifecycleControlResponse>? Reopen { get; init; }
    }
    private int inputAttachCount;
    internal ConcurrentQueue<Wire.AttachConversationRequest> AttachRequests { get; } = new();

    // Reads the same live registry as SnapshotForConversation unless a test overrides the reply.
    internal const string PendingQuestionsPath = "/agent.Agent/GetPendingQuestions";
    internal ConcurrentQueue<(string Chat, IReadOnlyDictionary<string, string> Headers)> PendingQuestionReads { get; } = new();
    internal Func<string, CancellationToken, Task<(StatusCode Status, Wire.InputRequestState? State)>>? PendingQuestions { get; set; }

    internal sealed record RenameScript(Wire.LifecycleIdentity Identity, string Token,
        Wire.LifecycleOwner Active, Wire.LifecycleOwner Target,
        StatusCode AcquireStatus = StatusCode.OK, bool TargetAttached = false, bool WrongOwner = false);
    internal const string RenamePath = "/agent.Agent/RenameConversation";
    internal ConcurrentQueue<(Wire.RenameConversationRequest Request, IReadOnlyDictionary<string, string> Headers,
        StatusCode Status)> RenameCalls { get; } = new();
    internal const string ArchivePath = "/agent.Agent/SetConversationArchived";
    internal ConcurrentQueue<(Wire.SetConversationArchivedRequest Request, IReadOnlyDictionary<string, string> Headers,
        StatusCode Status)> ArchiveCalls { get; } = new();
    // Stateful configuration, admitted only for the exact owner and its enrolled terminal.
    internal sealed class SettingsScript(Wire.GetConfigResponse config, string conversation, string epoch)
    {
        internal Wire.GetConfigResponse Config { get; } = config;
        internal string Conversation { get; } = conversation;
        internal string Epoch { get; set; } = epoch;
        internal ConcurrentQueue<Wire.UpdateConfigRequest> Writes { get; } = new();
        internal ConcurrentQueue<StatusCode> Admissions { get; } = new();
    }
    internal const string UpdateConfigPath = "/agent.Agent/UpdateConfig";
    internal SettingsScript? Settings { get; set; }

    // Exact tool detail; null emulates an agent without this RPC.
    internal ConcurrentQueue<Wire.GetToolCallRequest> ToolCallReads { get; } = new();
    internal Func<Wire.GetToolCallRequest, CancellationToken, Task<(StatusCode Status, Wire.GetToolCallResponse? Reply)>>? ToolCall { get; set; }

    // SubscribeTasks: one channel per open subscription; tests publish events in wire order.
    internal const string SubscribeTasksPath = "/agent.Agent/SubscribeTasks";
    internal sealed class TaskScript
    {
        private readonly object gate = new();
        private readonly Dictionary<string, Channel<Wire.TaskSubscriptionEvent>> current = new();
        private readonly Dictionary<string, int> opened = new(), open = new(), delivered = new();
        internal ConcurrentQueue<Wire.SubscribeTasksRequest> Requests { get; } = new();
        internal int Opened(string parent) { lock (gate) return opened.GetValueOrDefault(parent); }
        internal int Open(string parent) { lock (gate) return open.GetValueOrDefault(parent); }
        internal int Delivered(string parent) { lock (gate) return delivered.GetValueOrDefault(parent); }
        // False when no subscription for the parent is open (nothing can reach the client).
        internal bool TryPublish(string parent, Wire.TaskSubscriptionEvent item)
        {
            lock (gate) return current.TryGetValue(parent, out var feed) && feed.Writer.TryWrite(item);
        }
        internal Channel<Wire.TaskSubscriptionEvent> Start(Wire.SubscribeTasksRequest request)
        {
            var feed = Channel.CreateUnbounded<Wire.TaskSubscriptionEvent>();
            lock (gate)
            {
                Requests.Enqueue(request);
                current[request.ParentId] = feed;
                opened[request.ParentId] = opened.GetValueOrDefault(request.ParentId) + 1;
                open[request.ParentId] = open.GetValueOrDefault(request.ParentId) + 1;
            }
            return feed;
        }
        internal void Sent(string parent) { lock (gate) delivered[parent] = delivered.GetValueOrDefault(parent) + 1; }
        internal void End(string parent, Channel<Wire.TaskSubscriptionEvent> feed)
        {
            lock (gate)
            {
                open[parent]--;
                if (current.GetValueOrDefault(parent) == feed) current.Remove(parent);
            }
            feed.Writer.TryComplete();
        }
    }
    internal TaskScript? Tasks { get; set; }

    private StatusCode SettingsAdmission(HttpRequest request, SettingsScript script)
    {
        var status = SingleHeader(request, "cercano-conversation-id") != script.Conversation ||
            SingleHeader(request, "cercano-ownership-epoch") != script.Epoch ? StatusCode.FailedPrecondition
            : SingleHeader(request, "cercano-terminal-attachment") is not { } terminal || terminal != Terminals.LastOrDefault()
            ? StatusCode.PermissionDenied : StatusCode.OK;
        script.Admissions.Enqueue(status);
        return status;
    }

    private readonly RenameScript? rename;
    private readonly InputScript? inputs;
    private readonly Wire.Conversation[]? conversations;

    // null emulates an older agent that does not implement the policy RPC.
    private LoopbackAgent(bool? credentialsDisabled, Wire.SetCloudProfileKeyResponse keyReply, ViewerScript? viewer,
        McpScript? mcp, RoutingScript? routing, bool runtimeFeed, StatusCode firstSubscribeStatus,
        ContextEditScript? contextEdit, SubagentScript? subagents, InputScript? inputs,
        Wire.Conversation[]? conversations, RenameScript? rename)
    {
        this.rename = rename;
        this.inputs = inputs;
        this.conversations = conversations;
        host = new HostBuilder().ConfigureWebHost(web => web
            .UseKestrel(options => options.Listen(IPAddress.Loopback, 0,
                listener => listener.Protocols = HttpProtocols.Http2))
            .Configure(app => app.Run(context => HandleAsync(context, credentialsDisabled, keyReply, viewer, mcp,
                routing, runtimeFeed, firstSubscribeStatus, contextEdit, subagents))))
            .Build();
    }

    internal static async Task<LoopbackAgent> StartAsync(CancellationToken token,
        bool? credentialsDisabled = false, Wire.SetCloudProfileKeyResponse? keyReply = null, ViewerScript? viewer = null,
        McpScript? mcp = null, RoutingScript? routing = null, bool runtimeFeed = false,
        StatusCode firstSubscribeStatus = StatusCode.OK, ContextEditScript? contextEdit = null,
        SubagentScript? subagents = null, InputScript? inputs = null,
        Wire.Conversation[]? conversations = null, RenameScript? rename = null)
    {
        var agent = new LoopbackAgent(credentialsDisabled,
            keyReply ?? new Wire.SetCloudProfileKeyResponse { Ok = true }, viewer, mcp, routing, runtimeFeed,
            firstSubscribeStatus, contextEdit, subagents, inputs, conversations, rename);
        try
        {
            await agent.host.StartAsync(token);
            var addresses = agent.host.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!;
            agent.Address = new Uri(addresses.Addresses.Single()).Authority;
            return agent;
        }
        catch
        {
            await agent.DisposeAsync();
            throw;
        }
    }

    private async Task HandleAsync(HttpContext context, bool? credentialsDisabled,
        Wire.SetCloudProfileKeyResponse keyReply, ViewerScript? viewer, McpScript? mcp, RoutingScript? routing,
        bool runtimeFeed, StatusCode firstSubscribeStatus, ContextEditScript? contextEdit, SubagentScript? subagents)
    {
        var request = context.Request;
        var response = context.Response;
        if (request.Protocol != "HTTP/2" || !HttpMethods.IsPost(request.Method) ||
            request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) != true)
        {
            response.StatusCode = Status415UnsupportedMediaType;
            return;
        }

        var path = request.Path.Value ?? "";
        Calls.Enqueue(path);
        if (viewer != null)
            ViewerCalls.Enqueue((context.Connection.Id, request.Headers["x-cercano-development-token"].ToString()));
        IMessage reply;
        switch (path)
        {
            case ListPath:
                await ReadUnaryAsync(request, Wire.ListConversationsRequest.Parser, context.RequestAborted);
                if (conversations != null)
                {
                    reply = new Wire.ListConversationsResponse { Conversations = { conversations } };
                    break;
                }
                reply = new Wire.ListConversationsResponse
                {
                    Conversations =
                    {
                        new Wire.Conversation
                        {
                            Id = "fixture-chat", Title = "Loopback chat", ProjectDir = "/fixture/project",
                            Recap = "Fixture recap"
                        }
                    }
                };
                if (inputs != null)
                    ((Wire.ListConversationsResponse)reply).Conversations.Add(new Wire.Conversation { Id = "other-chat", Title = "Other chat" });
                break;
            case GetConversationPath:
                var conversationRequest = await ReadUnaryAsync(request, Wire.GetConversationRequest.Parser, context.RequestAborted);
                ConversationReads.Enqueue(conversationRequest.ConversationId);
                reply = conversations == null
                    ? new Wire.Conversation { Id = "fixture-chat", Title = "Server title", Recap = "Refreshed recap" }
                    : conversations.FirstOrDefault(c => c.Id == conversationRequest.ConversationId) ?? new();
                break;
            case "/agent.Agent/DecideToolPrompt":
                Decisions.Enqueue(await ReadUnaryAsync(request, Wire.DecideToolPromptRequest.Parser, context.RequestAborted));
                reply = new Wire.DecideToolPromptResponse { Ok = true };
                break;
            case NewChatPath when NewChatReply is { } newChat:
                NewChatRequests.Enqueue(await ReadUnaryAsync(request, Wire.ExecuteInNewChatRequest.Parser, context.RequestAborted));
                reply = newChat;
                break;
            case SetKeyPath:
                KeyRequests.Enqueue(await ReadUnaryAsync(request, Wire.SetCloudProfileKeyRequest.Parser,
                    context.RequestAborted));
                reply = keyReply;
                break;
            case PolicyPath when credentialsDisabled is bool disabled:
                await ReadUnaryAsync(request, Wire.GetCredentialPolicyRequest.Parser, context.RequestAborted);
                reply = new Wire.GetCredentialPolicyResponse { CredentialsDisabled = disabled };
                break;
            case IdentityPath when viewer != null:
                await ReadUnaryAsync(request, Wire.GetDevelopmentHostIdentityRequest.Parser, context.RequestAborted);
                reply = viewer.Identity;
                break;
            case AcquirePath when rename is { } broker:
                var targetRequest = await ReadUnaryAsync(request, Wire.LifecycleControlRequest.Parser, context.RequestAborted);
                AcquireCalls.Enqueue(new(targetRequest, LifecycleHeaders(request)));
                if (!RenameAuthenticated(request, broker) || !broker.Identity.Equals(targetRequest.Target))
                {
                    Reject(response, StatusCode.PermissionDenied);
                    return;
                }
                if (!new Wire.LifecycleOwner { Conversation = broker.Target.Conversation }.Equals(targetRequest.Owner) ||
                    targetRequest.LaunchAction != "" || targetRequest.LaunchOperation != "")
                {
                    Reject(response, StatusCode.InvalidArgument);
                    return;
                }
                if (broker.AcquireStatus != StatusCode.OK)
                {
                    Reject(response, broker.AcquireStatus);
                    return;
                }
                reply = new Wire.LifecycleControlResponse { Identity = broker.Identity,
                    Owner = broker.WrongOwner ? broker.Active : broker.Target };
                break;
            case RenamePath when rename is { } admission:
                var mutation = await ReadUnaryAsync(request, Wire.RenameConversationRequest.Parser, context.RequestAborted);
                var status = RenameAdmission(request, admission, mutation.ConversationId);
                RenameCalls.Enqueue((mutation, LifecycleHeaders(request), status));
                if (status != StatusCode.OK)
                {
                    Reject(response, status);
                    return;
                }
                conversations!.Single(c => c.Id == mutation.ConversationId).Title = mutation.Title;
                reply = new Wire.RenameConversationResponse { Ok = true };
                break;
            case ArchivePath when rename is { } archiveAdmission:
                var archive = await ReadUnaryAsync(request, Wire.SetConversationArchivedRequest.Parser, context.RequestAborted);
                var archiveStatus = RenameAdmission(request, archiveAdmission, archive.ConversationId);
                ArchiveCalls.Enqueue((archive, LifecycleHeaders(request), archiveStatus));
                if (archiveStatus != StatusCode.OK)
                {
                    Reject(response, archiveStatus);
                    return;
                }
                conversations!.Single(c => c.Id == archive.ConversationId).Archived = archive.Archived;
                reply = new Wire.SetConversationArchivedResponse { Ok = true };
                break;
            case AcquirePath when viewer?.Fresh is { } fresh:
                var acquisition = await ReadUnaryAsync(request, Wire.LifecycleControlRequest.Parser, context.RequestAborted);
                AcquireCalls.Enqueue(new(acquisition, LifecycleHeaders(request)));
                if (fresh.AcquireStatus != StatusCode.OK)
                {
                    response.ContentType = "application/grpc";
                    response.Headers["grpc-status"] = ((int)fresh.AcquireStatus).ToString(CultureInfo.InvariantCulture);
                    return;
                }
                var identity = acquisition.Target.Clone();
                if (fresh.WrongIdentity) identity.Store += "-different";
                reply = new Wire.LifecycleControlResponse
                {
                    Identity = identity,
                    Owner = new() { Host = viewer.Identity.HostInstance, Conversation = acquisition.Owner.Conversation, Epoch = fresh.Epoch }
                };
                break;
            case ReleasePath when viewer?.Fresh != null:
                var release = await ReadUnaryAsync(request, Wire.LifecycleControlRequest.Parser, context.RequestAborted);
                ReleaseCalls.Enqueue(new(release, LifecycleHeaders(request)));
                reply = new Wire.LifecycleControlResponse();
                break;
            case RetainedPath when viewer != null:
                var retained = await ReadUnaryAsync(request, Wire.CheckRetainedSessionRequest.Parser, context.RequestAborted);
                RetainedRequests.Enqueue(retained);
                var state = viewer.Fresh is { Stale: true } stale && retained.OwnershipEpoch == stale.Epoch
                    ? Wire.RetainedSessionState.Stale : Wire.RetainedSessionState.Retained;
                reply = new Wire.CheckRetainedSessionResponse { State = state };
                break;
            case "/agent.Agent/LifecycleResume" when inputs?.Reopen is { } reopen:
                var opening = await ReadUnaryAsync(request, Wire.LifecycleControlRequest.Parser, context.RequestAborted);
                reply = reopen(opening);
                break;
            case "/agent.Agent/ResumeConversation" when viewer != null || inputs?.Resume != null || inputs?.HistoryForConversation != null:
                var history = await ReadUnaryAsync(request, Wire.ResumeConversationRequest.Parser, context.RequestAborted);
                reply = inputs?.HistoryForConversation?.Invoke(history.ConversationId)
                    ?? (viewer == null ? inputs?.Resume?.Invoke() : null) ?? new Wire.ResumeConversationResponse();
                break;
            case PendingQuestionsPath when PendingQuestions != null || inputs?.SnapshotForConversation != null:
                var saved = await ReadUnaryAsync(request, Wire.GetPendingQuestionsRequest.Parser, context.RequestAborted);
                PendingQuestionReads.Enqueue((saved.ConversationId, LifecycleHeaders(request)));
                var pending = PendingQuestions is { } read ? await read(saved.ConversationId, context.RequestAborted)
                    : (StatusCode.OK, inputs!.SnapshotForConversation!(saved.ConversationId));
                if (pending.Item1 != StatusCode.OK)
                {
                    Reject(response, pending.Item1);
                    return;
                }
                reply = pending.Item2!;
                break;
            case "/agent.Agent/GetToolCall" when ToolCall is { } readToolCall:
                var toolCallRequest = await ReadUnaryAsync(request, Wire.GetToolCallRequest.Parser, context.RequestAborted);
                ToolCallReads.Enqueue(toolCallRequest);
                var (toolCallStatus, toolCallReply) = await readToolCall(toolCallRequest, context.RequestAborted);
                if (toolCallStatus != StatusCode.OK)
                {
                    Reject(response, toolCallStatus);
                    return;
                }
                reply = toolCallReply!;
                break;
            case OwnerAttach when viewer != null:
                var attachRequest = await ReadUnaryAsync(request, Wire.AttachConversationRequest.Parser, context.RequestAborted);
                AttachRequests.Enqueue(attachRequest);
                Terminals.Enqueue(request.Headers["cercano-terminal-attachment"].ToString());
                response.ContentType = "application/grpc";
                response.Headers["cercano-terminal-attached"] = "true";
                await response.Body.FlushAsync(context.RequestAborted);
                if (inputs is { } script && attachRequest.ObserveInputRequests)
                {
                    var first = Interlocked.Increment(ref inputAttachCount) == 1;
                    Wire.InputRequestState[] frames = script.SnapshotForConversation is { } snapshotForChat
                        ? [snapshotForChat(attachRequest.ConversationId)]
                        : first ? script.Frames : script.ReattachFrames ?? script.Frames;
                    foreach (var frame in frames)
                        await WriteInputAsync(response, frame, context.RequestAborted);
                    if (first && script.Changes is { } changes)
                    {
                        while (!Revoke.Task.IsCompleted)
                        {
                            var ready = changes.Reader.WaitToReadAsync(context.RequestAborted).AsTask();
                            if (await Task.WhenAny(ready, Revoke.Task) != ready || !await ready) break;
                            while (changes.Reader.TryRead(out var frame))
                                await WriteInputAsync(response, frame, context.RequestAborted);
                        }
                    }
                }
                await response.Body.FlushAsync(context.RequestAborted);
                await Revoke.Task.WaitAsync(context.RequestAborted);
                response.AppendTrailer("grpc-status", "7");
                return;
            case OwnerSend when viewer != null || inputs?.Turn != null:
                var send = await ReadUnaryAsync(request, Wire.ProcessRequestRequest.Parser, context.RequestAborted);
                OwnerSendHeaders.Enqueue(LifecycleHeaders(request));
                OwnerSendRequests.Enqueue(send);
                response.ContentType = "application/grpc";
                if (inputs?.Turn is { } turn)
                {
                    await turn(response, send, context.RequestAborted);
                    if (inputs.DropTurnTransport)
                    {
                        context.Abort();
                        return;
                    }
                    response.AppendTrailer("grpc-status", ((int)inputs.TurnStatus.StatusCode).ToString(CultureInfo.InvariantCulture));
                    if (inputs.TurnStatus.Detail.Length != 0)
                        response.AppendTrailer("grpc-message", Uri.EscapeDataString(inputs.TurnStatus.Detail));
                    return;
                }
                await WriteMessageAsync(response, new Wire.StreamProcessResponse { TokenDelta = new() { Content = "partial" } }, context.RequestAborted);
                response.AppendTrailer("grpc-status", "14");
                return;
            case ObservePath when viewer != null:
                await ObserveAsync(context, viewer);
                return;
            case GetOpenRuntimeStatusPath when runtimeFeed:
                RuntimeStatusRequests.Enqueue(await ReadUnaryAsync(request, Wire.GetOpenRuntimeStatusRequest.Parser,
                    context.RequestAborted));
                reply = new Wire.GetOpenRuntimeStatusResponse
                {
                    // Give a scripted retry a distinguishable snapshot before the normal live event.
                    Status = new()
                    {
                        Runtime = "llama_server",
                        Downloading = firstSubscribeStatus == StatusCode.OK || RuntimeStatusRequests.Count == 1
                    }
                };
                break;
            case SubscribeEventsPath when runtimeFeed:
                var subscribeStatus = firstSubscribeStatus != StatusCode.OK &&
                    Interlocked.Increment(ref runtimeSubscriptionCount) == 1 ? firstSubscribeStatus : StatusCode.OK;
                await StreamRuntimeEventsAsync(context, subscribeStatus);
                return;
            case CreateMcpPath when mcp != null:
                CreateMcpRequests.Enqueue(await ReadUnaryAsync(request, Wire.AddMcpServerRequest.Parser,
                    context.RequestAborted));
                if (mcp.CreateStatus != StatusCode.OK)
                {
                    response.ContentType = "application/grpc";
                    response.Headers["grpc-status"] = ((int)mcp.CreateStatus).ToString(CultureInfo.InvariantCulture);
                    return;
                }
                reply = new Wire.AddMcpServerResponse { Ok = true };
                break;
            case AddMcpPath when mcp != null:
                // The legacy RPC succeeds if called, even when CreateMcpServer is unavailable.
                await ReadUnaryAsync(request, Wire.AddMcpServerRequest.Parser, context.RequestAborted);
                reply = new Wire.AddMcpServerResponse { Ok = true };
                break;
            case RemoveMcpRegistrationPath when mcp != null:
            case RestartMcpRegistrationPath when mcp != null:
                ChangeMcpRequests.Enqueue(await ReadUnaryAsync(request, Wire.McpRegistrationRequest.Parser,
                    context.RequestAborted));
                if (mcp.ChangeStatus != StatusCode.OK)
                {
                    response.ContentType = "application/grpc";
                    response.Headers["grpc-status"] = ((int)mcp.ChangeStatus).ToString(CultureInfo.InvariantCulture);
                    return;
                }
                reply = path == RemoveMcpRegistrationPath
                    ? new Wire.RemoveMcpServerResponse { Ok = true }
                    : new Wire.RestartMcpServerResponse { Ok = true };
                break;
            case SetMcpEnabledPath when mcp != null:
                SetMcpEnabledRequests.Enqueue(await ReadUnaryAsync(request, Wire.SetMcpRegistrationEnabledRequest.Parser,
                    context.RequestAborted));
                if (mcp.ChangeStatus != StatusCode.OK)
                {
                    response.ContentType = "application/grpc";
                    response.Headers["grpc-status"] = ((int)mcp.ChangeStatus).ToString(CultureInfo.InvariantCulture);
                    return;
                }
                reply = new Wire.SetMcpRegistrationEnabledResponse { Ok = true };
                break;
            case RemoveMcpPath when mcp != null:
                // Legacy changes succeed if called, even when registration RPCs are unavailable.
                await ReadUnaryAsync(request, Wire.RemoveMcpServerRequest.Parser, context.RequestAborted);
                reply = new Wire.RemoveMcpServerResponse { Ok = true };
                break;
            case RestartMcpPath when mcp != null:
                await ReadUnaryAsync(request, Wire.RestartMcpServerRequest.Parser, context.RequestAborted);
                reply = new Wire.RestartMcpServerResponse { Ok = true };
                break;
            case ListMcpPath when mcp?.ListReply is { } listReply:
                await ReadUnaryAsync(request, Wire.ListMcpServersRequest.Parser, context.RequestAborted);
                reply = listReply;
                break;
            case SubscribeTasksPath when Tasks is { } taskScript:
                var subscription = await ReadUnaryAsync(request, Wire.SubscribeTasksRequest.Parser, context.RequestAborted);
                var taskFeed = taskScript.Start(subscription);
                try
                {
                    response.ContentType = "application/grpc";
                    await response.Body.FlushAsync(context.RequestAborted);
                    await foreach (var item in taskFeed.Reader.ReadAllAsync(context.RequestAborted))
                    {
                        await WriteMessageAsync(response, item, context.RequestAborted);
                        await response.Body.FlushAsync(context.RequestAborted);
                        taskScript.Sent(subscription.ParentId);
                    }
                    response.AppendTrailer("grpc-status", "0");
                }
                catch (OperationCanceledException) { }
                finally { taskScript.End(subscription.ParentId, taskFeed); }
                return;
            case "/agent.Agent/GetConfig" when Settings is { } settings:
                await ReadUnaryAsync(request, Wire.GetConfigRequest.Parser, context.RequestAborted);
                reply = settings.Config.Clone();
                break;
            case UpdateConfigPath when Settings is { } settings:
                var patch = await ReadUnaryAsync(request, Wire.UpdateConfigRequest.Parser, context.RequestAborted);
                if (SettingsAdmission(request, settings) is var admitted && admitted != StatusCode.OK)
                {
                    Reject(response, admitted);
                    return;
                }
                settings.Writes.Enqueue(patch);
                if (patch.AgentShutdownOnLastClient != "") settings.Config.AgentShutdownOnLastClient = patch.AgentShutdownOnLastClient == "true";
                if (patch.ToolLoopMaxIterations != "") settings.Config.ToolLoopMaxIterations = int.Parse(patch.ToolLoopMaxIterations, CultureInfo.InvariantCulture);
                if (patch.OllamaUrl != "") settings.Config.OllamaUrl = patch.OllamaUrl;
                if (patch.OpenRuntime != "") settings.Config.OpenRuntime = patch.OpenRuntime;
                if (patch.ModelTierKey != "") settings.Config.ModelTiers[patch.ModelTierKey] = patch.ModelTierValue;
                reply = new Wire.UpdateConfigResponse { Success = true };
                break;
            case GetCloudProvidersPath when routing != null:
                await ReadUnaryAsync(request, Wire.GetCloudProvidersRequest.Parser, context.RequestAborted);
                var snapshot = Interlocked.Increment(ref routingReadCount) == 1 ? routing.Initial : routing.Readback;
                var config = new Wire.GetCloudProvidersResponse();
                if (snapshot != null)
                {
                    config.Assignments = snapshot.Assignments;
                    config.CustomProfiles.Add(snapshot.Profiles);
                }
                if (routing.Providers is { } providers)
                    config.Providers.AddRange(providers);
                reply = config;
                break;
            case CompareAndUpdateRoutingPath when routing != null:
                RoutingUpdates.Enqueue(await ReadUnaryAsync(request, Wire.CompareAndUpdateRoutingRequest.Parser,
                    context.RequestAborted));
                if (Settings is { } owned && SettingsAdmission(request, owned) is var routeStatus && routeStatus != StatusCode.OK)
                {
                    Reject(response, routeStatus);
                    return;
                }
                if (routing.UpdateStatus != StatusCode.OK)
                {
                    response.ContentType = "application/grpc";
                    response.Headers["grpc-status"] = ((int)routing.UpdateStatus).ToString(CultureInfo.InvariantCulture);
                    return;
                }
                reply = new Wire.UpdateRoutingAssignmentsResponse { Ok = true, Warning = routing.Warning };
                break;
            case UpdateRoutingAssignmentsPath when routing != null:
                // The legacy write would succeed, but must never be used as a fallback.
                await ReadUnaryAsync(request, Wire.UpdateRoutingAssignmentsRequest.Parser, context.RequestAborted);
                reply = new Wire.UpdateRoutingAssignmentsResponse { Ok = true };
                break;
            case ProposePath when contextEdit != null:
                ProposeTimeouts.Enqueue(request.Headers["grpc-timeout"].ToString());
                ProposeRequests.Enqueue(await ReadUnaryAsync(request, Wire.ProposeContextEditRequest.Parser,
                    context.RequestAborted));
                if (contextEdit.Hang)
                {
                    response.ContentType = "application/grpc";
                    await Revoke.Task.WaitAsync(context.RequestAborted);
                    return;
                }
                if (contextEdit.ProposeStatus != StatusCode.OK)
                {
                    response.ContentType = "application/grpc";
                    response.Headers["grpc-status"] = ((int)contextEdit.ProposeStatus).ToString(CultureInfo.InvariantCulture);
                    return;
                }
                reply = contextEdit.Propose ?? new Wire.ProposeContextEditResponse();
                break;
            case DeleteTurnsPath when contextEdit != null:
                DeleteTurnsTimeouts.Enqueue(request.Headers["grpc-timeout"].ToString());
                DeleteTurnsRequests.Enqueue(await ReadUnaryAsync(request, Wire.DeleteConversationTurnsRequest.Parser,
                    context.RequestAborted));
                if (contextEdit.DeleteStatus != StatusCode.OK)
                {
                    response.ContentType = "application/grpc";
                    response.Headers["grpc-status"] = ((int)contextEdit.DeleteStatus).ToString(CultureInfo.InvariantCulture);
                    return;
                }
                reply = contextEdit.Delete ?? new Wire.DeleteConversationTurnsResponse();
                break;
            case "/agent.Agent/ListSubAgents" when subagents != null:
                SubagentLists.Enqueue((await ReadUnaryAsync(request, Wire.ListSubAgentsRequest.Parser,
                    context.RequestAborted)).ParentId);
                if (subagents.ListStatus != StatusCode.OK)
                {
                    response.ContentType = "application/grpc";
                    response.Headers["grpc-status"] = ((int)subagents.ListStatus).ToString(CultureInfo.InvariantCulture);
                    response.Headers["grpc-message"] = "fixture-secret";
                    return;
                }
                reply = new Wire.ListSubAgentsResponse { Subagents = { subagents.Children } };
                break;
            case "/agent.Agent/DismissSubAgent" when subagents != null:
            case "/agent.Agent/ReopenSubAgent" when subagents != null:
                var dismiss = path.EndsWith("/DismissSubAgent", StringComparison.Ordinal);
                if (dismiss)
                    SubagentDismissals.Enqueue((await ReadUnaryAsync(request, Wire.DismissSubAgentRequest.Parser,
                        context.RequestAborted)).ConversationId);
                else
                    SubagentReopens.Enqueue((await ReadUnaryAsync(request, Wire.ReopenSubAgentRequest.Parser,
                        context.RequestAborted)).ConversationId);
                var writeStatus = dismiss ? subagents.DismissStatus : subagents.ReopenStatus;
                if (writeStatus != StatusCode.OK)
                {
                    response.ContentType = "application/grpc";
                    response.Headers["grpc-status"] = ((int)writeStatus).ToString(CultureInfo.InvariantCulture);
                    return;
                }
                reply = dismiss ? new Wire.DismissSubAgentResponse() : new Wire.ReopenSubAgentResponse();
                break;
            case "/agent.Agent/GetConversationTurns" when subagents != null:
                ChildTurnReads.Enqueue((await ReadUnaryAsync(request, Wire.GetConversationTurnsRequest.Parser,
                    context.RequestAborted)).ConversationId);
                reply = new Wire.GetConversationTurnsResponse { Turns = { subagents.Turns ?? [] } };
                break;
            default:
                response.ContentType = "application/grpc";
                response.Headers["grpc-status"] = "12"; // Trailers-only UNIMPLEMENTED.
                return;
        }

        response.ContentType = "application/grpc";
        await WriteMessageAsync(response, reply, context.RequestAborted);
        response.AppendTrailer("grpc-status", "0");
    }

    private static void Reject(HttpResponse response, StatusCode status)
    {
        response.ContentType = "application/grpc";
        response.Headers["grpc-status"] = ((int)status).ToString(CultureInfo.InvariantCulture);
    }

    private static string? SingleHeader(HttpRequest request, string key) =>
        request.Headers.TryGetValue(key, out var values) && values.Count == 1 &&
        values[0] is { Length: > 0 } value && !value.Contains(',') ? value : null;

    private static bool RenameAuthenticated(HttpRequest request, RenameScript script) =>
        SingleHeader(request, "x-cercano-development-host") == script.Identity.Host &&
        SingleHeader(request, "x-cercano-development-token") == script.Token;

    // Mirrors terminal_attachment.go and the broker's exact-owner/active-terminal admission.
    private StatusCode RenameAdmission(HttpRequest request, RenameScript script, string id)
    {
        if (!RenameAuthenticated(request, script)) return StatusCode.PermissionDenied;
        var host = SingleHeader(request, "cercano-host-instance");
        var epoch = SingleHeader(request, "cercano-ownership-epoch");
        var terminal = SingleHeader(request, "cercano-terminal-attachment");
        if (id.Length == 0 || SingleHeader(request, "cercano-conversation-id") != id || host == null ||
            epoch == null || terminal == null || request.Headers.ContainsKey("cercano-takeover-terminal"))
            return StatusCode.InvalidArgument;
        var owner = id == script.Active.Conversation ? script.Active : script.Target;
        if (owner.Conversation != id || owner.Host != host || owner.Epoch != epoch) return StatusCode.FailedPrecondition;
        if (owner == script.Target && script.TargetAttached || owner == script.Active && terminal != Terminals.FirstOrDefault())
            return StatusCode.AlreadyExists;
        return StatusCode.OK;
    }

    private static IReadOnlyDictionary<string, string> LifecycleHeaders(HttpRequest request) => request.Headers
        .Where(h => h.Key.StartsWith("cercano-", StringComparison.OrdinalIgnoreCase) ||
            h.Key.StartsWith("x-cercano-", StringComparison.OrdinalIgnoreCase))
        .ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString());

    private async Task ObserveAsync(HttpContext context, ViewerScript viewer)
    {
        var index = Interlocked.Increment(ref observeCount) - 1;
        var token = context.RequestAborted;
        var request = await ReadUnaryAsync(context.Request, Wire.AttachConversationRequest.Parser, token);
        ObserveRequests.Enqueue((request, context.Request.Headers.TryGetValue(LifetimeHeader, out var lifetime)
            ? lifetime.ToString() : null));

        var response = context.Response;
        response.ContentType = "application/grpc";
        if (index >= viewer.Replies.Length)
        {
            response.Headers["grpc-status"] = "12";
            return;
        }

        var reply = viewer.Replies[index];
        if (reply.Lifetime != null)
            response.Headers[LifetimeHeader] = reply.Lifetime;
        foreach (var message in reply.Messages)
            await WriteMessageAsync(response, message, token);
        response.AppendTrailer("grpc-status", ((int)reply.Status).ToString(CultureInfo.InvariantCulture));
    }

    private static async Task StreamRuntimeEventsAsync(HttpContext context, StatusCode status)
    {
        var token = context.RequestAborted;
        await ReadUnaryAsync(context.Request, Wire.SubscribeEventsRequest.Parser, token);
        var response = context.Response;
        response.ContentType = "application/grpc";
        if (status != StatusCode.OK)
        {
            response.Headers["grpc-status"] = ((int)status).ToString(CultureInfo.InvariantCulture);
            return;
        }

        await WriteMessageAsync(response, new Wire.ClientEvent
        {
            ConfigChanged = new() { Field = "cloud_model", Value = "fixture-model" }
        }, token);
        await WriteMessageAsync(response, new Wire.ClientEvent
        {
            OpenRuntimeStatusChanged = new()
            {
                Status = new() { Runtime = "mistralrs", Ok = true, Message = "fixture-secret-not-a-credential" }
            }
        }, token);
        await response.Body.FlushAsync(token);
        await Task.Delay(Timeout.Infinite, token);
    }

    internal static async Task WriteMessageAsync(HttpResponse response, IMessage message, CancellationToken token)
    {
        var payload = message.ToByteArray();
        var header = new byte[5]; // Uncompressed flag followed by big-endian message length.
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);
        await response.Body.WriteAsync(header, token);
        await response.Body.WriteAsync(payload, token);
    }

    private static async Task WriteInputAsync(HttpResponse response, Wire.InputRequestState frame, CancellationToken token)
    {
        await WriteMessageAsync(response, new Wire.StreamProcessResponse { InputRequests = frame }, token);
        await response.Body.FlushAsync(token);
    }

    private static async Task<T> ReadUnaryAsync<T>(HttpRequest request, MessageParser<T> parser,
        CancellationToken token) where T : IMessage<T>
    {
        var header = new byte[5];
        await request.Body.ReadExactlyAsync(header, token);
        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
        if (header[0] != 0 || length is < 0 or > 64 * 1024)
            throw new InvalidDataException("Expected a small, uncompressed gRPC request.");

        var payload = new byte[length];
        await request.Body.ReadExactlyAsync(payload, token);
        if (await request.Body.ReadAsync(header.AsMemory(0, 1), token) != 0)
            throw new InvalidDataException("Expected exactly one gRPC request message.");
        return parser.ParseFrom(payload);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await host.StopAsync(timeout.Token);
        }
        finally
        {
            if (host is IAsyncDisposable asyncHost)
                await asyncHost.DisposeAsync();
            else
                host.Dispose();
        }
    }
}
