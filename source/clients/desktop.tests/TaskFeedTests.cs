using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class TaskFeedTests
{
    private const string Conversation = "parent-chat";
    private const string SubscriptionPath = "/agent.Agent/SubscribeTasks";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamsEventsOnceWithExactCursorsAndHonorsCancellation(bool cancel)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var enumeration = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var requests = new ConcurrentQueue<(string? Path, Wire.SubscribeTasksRequest Request)>();
        var serverCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Wire.TaskSubscriptionEvent[] events =
        [
            new() { Task = new() { TaskId = "task-a", ChildId = "child-a", Status = "running" } },
            new() { SnapshotComplete = true },
            new() { Progress = new() { TaskId = "task-a", Sequence = 8, Kind = "note" } }
        ];

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            endpoint => endpoint.Protocols = HttpProtocols.Http2));
        await using var app = builder.Build();
        app.Run(async context =>
        {
            var aborted = context.RequestAborted;
            using var registration = aborted.Register(() => serverCancelled.TrySetResult());
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, aborted);
            var frame = body.ToArray();
            requests.Enqueue((context.Request.Path.Value, Wire.SubscribeTasksRequest.Parser.ParseFrom(frame[5..])));
            context.Response.ContentType = "application/grpc";
            foreach (var item in events)
            {
                var payload = item.ToByteArray();
                var header = new byte[5];
                BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);
                await context.Response.Body.WriteAsync(header, aborted);
                await context.Response.Body.WriteAsync(payload, aborted);
            }
            await context.Response.Body.FlushAsync(aborted);
            if (cancel)
                await Task.Delay(Timeout.Infinite, aborted);
            else
                context.Response.AppendTrailer("grpc-status", "14"); // UNAVAILABLE must surface, not retry.
        });
        await app.StartAsync(timeout.Token);
        using var session = await AgentSession.AttachAsync(new Uri(Assert.Single(app.Urls)).Authority, timeout.Token);
        ITaskFeed feed = session;
        var cursors = new Dictionary<string, long> { ["task-a"] = 7, ["task-b"] = 3_000_000_000 };
        await using var reader = feed.FollowTasksAsync(Conversation, cursors, timeout.Token)
            .GetAsyncEnumerator(enumeration.Token);
        foreach (var item in events)
        {
            Assert.True(await reader.MoveNextAsync());
            Assert.Equal(item, reader.Current);
        }
        if (cancel) enumeration.Cancel();
        var error = await Assert.ThrowsAsync<RpcException>(() => reader.MoveNextAsync().AsTask());
        Assert.Equal(cancel ? StatusCode.Cancelled : StatusCode.Unavailable, error.StatusCode);
        if (cancel) await serverCancelled.Task.WaitAsync(timeout.Token);

        var (path, request) = Assert.Single(requests);
        Assert.Equal(SubscriptionPath, path);
        Assert.Equal(Conversation, request.ParentId);
        Assert.Equal(cursors.OrderBy(pair => pair.Key), request.Cursors.OrderBy(cursor => cursor.TaskId)
            .Select(cursor => KeyValuePair.Create(cursor.TaskId, cursor.Sequence)));
    }

    private sealed class UnixPinTheoryAttribute : TheoryAttribute
    {
        public UnixPinTheoryAttribute()
        {
            if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
                Skip = "Pinned sessions require private Unix token files on macOS or Linux.";
        }
    }

    [UnixPinTheory]
    [InlineData(true, Conversation)]
    [InlineData(false, "other-chat")]
    public async Task RejectsViewerAndWrongPinnedParentBeforeSending(bool viewer, string parent)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var identity = new Wire.GetDevelopmentHostIdentityResponse
        {
            HostInstance = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", SchemaVersion = 1
        };
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, credentialsDisabled: true,
            viewer: new LoopbackAgent.ViewerScript(identity));
        var root = Directory.CreateTempSubdirectory("task-feed-");
        try
        {
            var tokenFile = Path.Combine(root.FullName, "token");
            var pinFile = Path.Combine(root.FullName, "selection.json");
            await File.WriteAllTextAsync(tokenFile, new string('a', 64), timeout.Token);
            await File.WriteAllTextAsync(pinFile, JsonSerializer.Serialize(new
            {
                Endpoint = agent.Address, TokenFile = tokenFile, Conversation, Epoch = "fixture-epoch",
                Identity = new
                {
                    Host = identity.HostInstance, identity.Build, identity.Contract,
                    Schema = identity.SchemaVersion, Store = "fixture-store"
                }
            }), timeout.Token);
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.SetUnixFileMode(pinFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            using var session = await AgentSession.AttachPinnedAsync(pinFile, timeout.Token, observe: viewer);
            await using var reader = ((ITaskFeed)session).FollowTasksAsync(parent, new Dictionary<string, long>(),
                timeout.Token).GetAsyncEnumerator();
            await Assert.ThrowsAsync<InvalidOperationException>(() => reader.MoveNextAsync().AsTask());
            Assert.DoesNotContain(SubscriptionPath, agent.Calls);
        }
        finally { root.Delete(recursive: true); }
    }

    // Every progress kind projects without copying private payload fields (args, output,
    // reasoning, keys, paths) or inventing generic summaries (TaskTranscript.cs).
    [Theory]
    [InlineData("dispatch_start", """{"task":"Assigned work","api_key":"dummy-key","work_dir":"/private/dummy-key"}""", "Assigned work")]
    [InlineData("model_response", """{"blocks":[{"type":"reasoning","text":"dummy-key"},{"type":"tool_use","name":"t","input":{"k":"dummy-key"}}]}""", null)]
    [InlineData("tool_call", """{"tool_use_id":"u","tool_name":"terminal","args":"dummy-key"}""", "terminal")]
    [InlineData("tool_call", """{"tool_use_id":"u","tool_name":"rm -rf dummy-key"}""", "Tool")]
    [InlineData("tool_result", """{"tool_use_id":"u","tool_name":"terminal","content":"dummy-key","is_error":true}""", "terminal")]
    [InlineData("tool_result", "not JSON: dummy-key", null)]
    [InlineData("tool_result", "[]", null)]
    [InlineData("note", """{"text":""}""", null)]
    [InlineData("model_request", """{"system":"dummy-key"}""", null)]
    [InlineData("unknown-dummy-key", """{"text":"dummy-key"}""", null)]
    public void ProjectsOnlySafeProgressFields(string kind, string payload, string? expected)
    {
        var rows = new TranscriptRows();
        new TaskTranscript(rows).Apply(new Wire.TaskProgressRecord
        {
            Kind = kind, PayloadJson = payload, TaskId = "dummy-key", ChildId = "dummy-key", Sequence = 1
        }, epoch: 0);
        var texts = Enumerable.Range(0, rows.Count).Select(i => rows[i].Text).ToArray();
        Assert.All(texts, text => Assert.DoesNotContain("dummy-key", text));
        Assert.All(Enumerable.Range(0, rows.Count), i => Assert.Null(rows[i].ToolUseId));
        if (expected == null) Assert.Empty(texts);
        else Assert.Contains(texts, text => text.Contains(expected));
    }
}
