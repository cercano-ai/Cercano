using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Xunit;
using Wire = global::Agent;
using Event = global::Agent.ResumeConversationViewportFirstEvent;
using Kind = global::Agent.ResumeConversationViewportFirstEvent.Types.Kind;

namespace Cercano.Desktop.Tests;

public sealed class HistoryReaderTests
{
    private const string Id = "history-fixture";
    private const string Viewport = "StreamResumeConversationViewportFirst";
    private const string Stream = "StreamResumeConversation";
    private const string Unary = "ResumeConversation";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task YieldsViewportBeforeBackfillAndPreservesChronologicalOrder(bool hydrateEarly)
    {
        using var timeout = Timeout();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hydration = Page(Kind.HydrationComplete, 3, 5);
        var older = Page(Kind.Older, 1, 5, "b", "c");
        var oldest = Page(Kind.Older, 0, 5, "a");
        var complete = Page(Kind.BackfillComplete, 0, 5);
        var tail = Page(Kind.Tail, 3, 5, "d", "e");
        tail.DevWorkDir = Path.Combine(Environment.CurrentDirectory, "example", "..", "repo");
        tail.Turns[0].ContentJson = "[{\"type\":\"text\",\"text\":\"d\"}]";
        IMessage[] messages = hydrateEarly
            ? [tail, hydration, older, oldest, complete]
            : [tail, older, oldest, complete, hydration];
        await using var agent = await Fixture.StartAsync(timeout.Token,
            (Viewport, new Reply(StatusCode.OK, messages, release.Task)));
        using var channel = GrpcChannel.ForAddress(agent.Address);
        await using var pages = HistoryReader.ReadAsync(new Wire.Agent.AgentClient(channel), Id, timeout.Token)
            .GetAsyncEnumerator();

        Assert.True(await pages.MoveNextAsync()); // The server is still waiting to send backfill.
        Assert.False(pages.Current.Prepend);
        Assert.Equal((Path.Combine(Environment.CurrentDirectory, "repo"), true), AgentSession.ResolveFolder(pages.Current.DevWorkDir));
        Assert.Equal((Environment.CurrentDirectory, false), AgentSession.ResolveFolder("relative"));
        Assert.Equal((Environment.CurrentDirectory, false), AgentSession.ResolveFolder(""));
        Assert.Equal(tail.Turns.ToArray(), pages.Current.Turns.ToArray());
        var ids = pages.Current.Turns.Select(t => t.Id).ToList();
        release.SetResult();
        var prepends = 0;
        while (await pages.MoveNextAsync())
        {
            Assert.True(pages.Current.Prepend);
            ids.InsertRange(0, pages.Current.Turns.Select(t => t.Id));
            prepends++;
        }
        Assert.Equal(2, prepends);
        Assert.Equal(new[] { "a", "b", "c", "d", "e" }, ids);
        Assert.Equal(new[] { Viewport }, agent.Calls.ToArray());
    }

    [Theory]
    [InlineData(Viewport)]
    [InlineData(Stream)]
    [InlineData(Unary)]
    public async Task EmptyHistoryDoesNotEmitPagesOrProbeBeyondTheSuccessfulRpc(string method)
    {
        using var timeout = Timeout();
        IMessage[] messages = method switch
        {
            Viewport => [Page(Kind.Tail, 0, 0), Page(Kind.BackfillComplete, 0, 0), Page(Kind.HydrationComplete, 0, 0)],
            Unary => [new Wire.ResumeConversationResponse()],
            _ => []
        };
        await using var agent = await Fixture.StartAsync(timeout.Token, (method, new Reply(StatusCode.OK, messages)));
        Assert.Empty(await ReadAsync(agent, timeout.Token));
        Assert.Equal(method switch { Viewport => [Viewport], Stream => [Viewport, Stream], _ => [Viewport, Stream, Unary] },
            agent.Calls.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnimplementedBeforeFirstMessageFallsBackToChronologicalAppend(bool unary)
    {
        using var timeout = Timeout();
        var replies = unary
            ? (Unary, new Reply(StatusCode.OK, [new Wire.ResumeConversationResponse { Turns = { Turn("a"), Turn("b"), Turn("c") } }]))
            : (Stream, new Reply(StatusCode.OK, [new Wire.ResumeConversationChunk { Turns = { Turn("a"), Turn("b") } },
                new Wire.ResumeConversationChunk { Turns = { Turn("c") } }]));
        await using var agent = await Fixture.StartAsync(timeout.Token, replies);
        var pages = await ReadAsync(agent, timeout.Token);

        Assert.Equal(unary ? 1 : 2, pages.Count);
        Assert.All(pages, page => Assert.False(page.Prepend));
        Assert.Equal(new[] { "a", "b", "c" }, pages.SelectMany(p => p.Turns).Select(t => t.Id));
        Assert.Equal(unary ? new[] { Viewport, Stream, Unary } : new[] { Viewport, Stream }, agent.Calls.ToArray());
    }

    [Theory]
    [InlineData("empty stream")]
    [InlineData("missing hydration")]
    [InlineData("missing backfill")]
    [InlineData("gap")]
    [InlineData("overlap")]
    [InlineData("bad tail")]
    [InlineData("changed total")]
    [InlineData("early backfill")]
    [InlineData("duplicate marker")]
    [InlineData("bad hydration index")]
    [InlineData("wrong conversation")]
    [InlineData("unknown kind")]
    [InlineData("event error")]
    public async Task MalformedViewportFailsWithoutFallback(string problem)
    {
        using var timeout = Timeout();
        var tail = Page(Kind.Tail, 2, 3, "c");
        var older = Page(Kind.Older, 0, 3, "a", "b");
        var hydrated = Page(Kind.HydrationComplete, 2, 3);
        var backfilled = Page(Kind.BackfillComplete, 0, 3);
        Event[] messages = problem switch
        {
            "empty stream" => [],
            "missing hydration" => [tail, older, backfilled],
            "missing backfill" => [tail, hydrated, older],
            "gap" => [tail, Page(Kind.Older, 0, 3, "a")],
            "overlap" => [tail, Page(Kind.Older, 1, 3, "b", "c")],
            "bad tail" => [Page(Kind.Tail, -1, 3, "c")],
            "changed total" => [tail, Page(Kind.Older, 0, 4, "a", "b")],
            "early backfill" => [tail, backfilled],
            "duplicate marker" => [tail, older, hydrated, backfilled, backfilled],
            "bad hydration index" => [tail, older, Page(Kind.HydrationComplete, 0, 3)],
            "wrong conversation" => [new() { ConversationId = "wrong", Kind = Kind.Tail }],
            "unknown kind" => [Page((Kind)99, 0, 0)],
            "event error" => [new() { ConversationId = Id, Kind = Kind.Tail, Error = "resume failed" }],
            _ => throw new ArgumentOutOfRangeException(nameof(problem))
        };
        await using var agent = await Fixture.StartAsync(timeout.Token, (Viewport, new Reply(StatusCode.OK, messages)));

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(agent, timeout.Token));
        Assert.Equal(new[] { Viewport }, agent.Calls.ToArray());
    }

    [Theory]
    [InlineData(Viewport, StatusCode.Unavailable, false)]
    [InlineData(Stream, StatusCode.PermissionDenied, false)]
    [InlineData(Viewport, StatusCode.Unimplemented, true)]
    [InlineData(Stream, StatusCode.Unimplemented, true)]
    public async Task RpcErrorsNeverFallbackExceptEarlyUnimplemented(string method, StatusCode status, bool sendMessage)
    {
        using var timeout = Timeout();
        // Even an empty data event prevents fallback. For viewport, also verify that
        // both completion markers cannot hide a failed terminal gRPC status.
        IMessage[] messages = !sendMessage ? [] : method == Stream ? [new Wire.ResumeConversationChunk()] :
            [Page(Kind.Tail, 0, 0), Page(Kind.HydrationComplete, 0, 0), Page(Kind.BackfillComplete, 0, 0)];
        await using var agent = await Fixture.StartAsync(timeout.Token, (method, new Reply(status, messages)));

        var error = await Assert.ThrowsAsync<RpcException>(() => ReadAsync(agent, timeout.Token));
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(method == Viewport ? new[] { Viewport } : new[] { Viewport, Stream }, agent.Calls.ToArray());
    }

    [Fact]
    public async Task CancellationWhileAwaitingBackfillStopsTheReadWithoutFallback()
    {
        using var timeout = Timeout();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var agent = await Fixture.StartAsync(timeout.Token,
            (Viewport, new Reply(StatusCode.OK, [Page(Kind.Tail, 1, 2, "b")], release.Task)));
        using var channel = GrpcChannel.ForAddress(agent.Address);
        // Supply the token to enumeration rather than to ReadAsync directly.
        await using var pages = HistoryReader.ReadAsync(new Wire.Agent.AgentClient(channel), Id, default)
            .GetAsyncEnumerator(cancel.Token);
        Assert.True(await pages.MoveNextAsync());

        var next = pages.MoveNextAsync().AsTask();
        cancel.Cancel();
        var error = await Assert.ThrowsAsync<RpcException>(() => next.WaitAsync(timeout.Token));
        Assert.Equal(StatusCode.Cancelled, error.StatusCode);
        Assert.Equal(new[] { Viewport }, agent.Calls.ToArray());
    }

    private static CancellationTokenSource Timeout() => new(TimeSpan.FromSeconds(10));

    private static async Task<List<HistoryPage>> ReadAsync(Fixture agent, CancellationToken token)
    {
        using var channel = GrpcChannel.ForAddress(agent.Address);
        var result = new List<HistoryPage>();
        await foreach (var page in HistoryReader.ReadAsync(new Wire.Agent.AgentClient(channel), Id, token))
            result.Add(page);
        return result;
    }

    private static Wire.PersistedTurn Turn(string id) => new() { Id = id, ConversationId = Id, Content = id };

    private static Event Page(Kind kind, int index, int total, params string[] ids) => new()
    {
        Kind = kind, ConversationId = Id, StartIndex = index, TotalTurns = total, Turns = { ids.Select(Turn) }
    };

    private sealed record Reply(StatusCode Status, IMessage[] Messages, Task? PauseAfterFirst = null);

    private sealed class Fixture(WebApplication app, ConcurrentQueue<string> calls) : IAsyncDisposable
    {
        public string Address => app.Urls.Single();
        public ConcurrentQueue<string> Calls => calls;

        public static async Task<Fixture> StartAsync(CancellationToken token, params (string Method, Reply Reply)[] script)
        {
            var replies = script.ToDictionary(entry => entry.Method, entry => entry.Reply);
            var calls = new ConcurrentQueue<string>();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
                listener => listener.Protocols = HttpProtocols.Http2));
            var app = builder.Build();
            app.Run(async context =>
            {
                const string prefix = "/agent.Agent/";
                var path = context.Request.Path.Value ?? "";
                var method = path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path;
                calls.Enqueue(method);
                var ct = context.RequestAborted;
                using var request = new MemoryStream();
                await context.Request.Body.CopyToAsync(request, ct);
                var wire = request.ToArray();
                if (wire.Length < 5 || wire[0] != 0 || BinaryPrimitives.ReadInt32BigEndian(wire.AsSpan(1)) != wire.Length - 5)
                    throw new InvalidDataException("Expected one uncompressed gRPC request.");
                var id = method == Viewport
                    ? Wire.ResumeConversationViewportFirstRequest.Parser.ParseFrom(wire, 5, wire.Length - 5).ConversationId
                    : Wire.ResumeConversationRequest.Parser.ParseFrom(wire, 5, wire.Length - 5).ConversationId;
                if (id != Id)
                    throw new InvalidDataException("Unexpected conversation ID.");

                var reply = replies.GetValueOrDefault(method) ?? new Reply(StatusCode.Unimplemented, []);
                var response = context.Response;
                response.ContentType = "application/grpc";
                var status = ((int)reply.Status).ToString(CultureInfo.InvariantCulture);
                if (reply.Messages.Length == 0)
                {
                    response.Headers["grpc-status"] = status;
                    return;
                }
                for (var i = 0; i < reply.Messages.Length; i++)
                {
                    var payload = reply.Messages[i].ToByteArray();
                    var frame = new byte[5 + payload.Length];
                    BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), payload.Length);
                    payload.CopyTo(frame, 5);
                    await response.Body.WriteAsync(frame, ct);
                    await response.Body.FlushAsync(ct);
                    if (i == 0 && reply.PauseAfterFirst is { } pause)
                        await pause.WaitAsync(ct);
                }
                response.AppendTrailer("grpc-status", status);
            });
            try
            {
                await app.StartAsync(token);
                return new Fixture(app, calls);
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await app.StopAsync(timeout.Token); }
            finally { await app.DisposeAsync(); }
        }
    }
}
