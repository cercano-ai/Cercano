using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class ToolListSessionTests : IAsyncLifetime
{
    private const string ListToolsPath = "/agent.Agent/ListTools";
    private const string InvokeToolPath = "/agent.Agent/InvokeTool";
    private const string PermissionPath = "/agent.Agent/GetPermissionMode";
    private const string PolicyPath = "/agent.Agent/GetCredentialPolicy";
    private const string IdentityPath = "/agent.Agent/GetDevelopmentHostIdentity";
    private const string RetainedPath = "/agent.Agent/CheckRetainedSession";
    private const string AttachPath = "/agent.Agent/AttachConversation";

    private sealed class Script
    {
        public Wire.ListToolsResponse? ListReply;
        public Wire.InvokeToolResponse? InvokeReply;
        public string PermissionMode = "";
        public StatusCode ListStatus = StatusCode.OK;
        public StatusCode InvokeStatus = StatusCode.OK;
        public bool ListHang;
        public bool InvokeHang;
    }

    private readonly AgentSessionTests.CredentialEnvironment environment = new(null);
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    private readonly string root = Directory.CreateTempSubdirectory("tool-fixture-").FullName;
    private readonly Script script = new();
    private readonly ConcurrentQueue<Wire.ListToolsRequest> lists = new();
    private readonly ConcurrentQueue<Wire.InvokeToolRequest> invokes = new();
    private readonly ConcurrentQueue<Wire.GetPermissionModeRequest> permissions = new();
    private readonly ConcurrentQueue<string> paths = new();
    private readonly ConcurrentQueue<string> listTimeouts = new();
    private readonly ConcurrentQueue<string> invokeTimeouts = new();
    private WebApplication host = null!;
    private string address = "";

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
        host = builder.Build();
        host.Run(HandleAsync);
        await host.StartAsync(timeout.Token);
        address = new Uri(host.Urls.Single()).Authority;
    }

    public async Task DisposeAsync()
    {
        await host.StopAsync(timeout.Token);
        await host.DisposeAsync();
        timeout.Dispose();
        environment.Dispose();
        Directory.Delete(root, true);
    }

    private async Task HandleAsync(HttpContext context)
    {
        var response = context.Response;
        var token = context.RequestAborted;
        response.ContentType = "application/grpc";
        switch (context.Request.Path.Value)
        {
            case PolicyPath:
                await WriteUnaryAsync(response, new Wire.GetCredentialPolicyResponse { CredentialsDisabled = false }, token);
                return;
            case IdentityPath:
                await WriteUnaryAsync(response, new Wire.GetDevelopmentHostIdentityResponse
                { HostInstance = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", SchemaVersion = 1 }, token);
                return;
            case RetainedPath:
                await WriteUnaryAsync(response, new Wire.CheckRetainedSessionResponse { State = Wire.RetainedSessionState.Retained }, token);
                return;
            case AttachPath:
                response.Headers["cercano-terminal-attached"] = "true";
                await context.Request.Body.CopyToAsync(Stream.Null, token);
                await response.Body.FlushAsync(token);
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) { }
                return;
            case ListToolsPath:
                paths.Enqueue(ListToolsPath);
                listTimeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                lists.Enqueue(await ReadUnaryAsync(context.Request, Wire.ListToolsRequest.Parser, token));
                await RunUnaryAsync(response, token, script.ListReply!, script.ListStatus, script.ListHang);
                return;
            case InvokeToolPath:
                paths.Enqueue(InvokeToolPath);
                invokeTimeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                invokes.Enqueue(await ReadUnaryAsync(context.Request, Wire.InvokeToolRequest.Parser, token));
                await RunUnaryAsync(response, token, script.InvokeReply!, script.InvokeStatus, script.InvokeHang);
                return;
            case PermissionPath:
                paths.Enqueue(PermissionPath);
                permissions.Enqueue(await ReadUnaryAsync(context.Request, Wire.GetPermissionModeRequest.Parser, token));
                await WriteUnaryAsync(response, new Wire.GetPermissionModeResponse { Mode = script.PermissionMode }, token);
                return;
            default:
                response.Headers["grpc-status"] = "12";
                return;
        }
    }

    private async Task RunUnaryAsync(HttpResponse response, CancellationToken token, IMessage reply,
        StatusCode status, bool hang)
    {
        if (hang)
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { }
            return;
        }
        if (status != StatusCode.OK)
        {
            response.Headers["grpc-status"] = ((int)status).ToString();
            return;
        }
        await WriteUnaryAsync(response, reply, token);
    }

    [Fact]
    public async Task ListToolsReturnsTheRegisteredTools()
    {
        script.ListReply = new Wire.ListToolsResponse
        {
            Tools =
            {
                new Wire.BuiltinTool { Name = "ls", Permission = "R", Description = "list files" },
                new Wire.BuiltinTool { Name = "edit", Permission = "W", Description = "write files", Destructive = true }
            }
        };
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var tools = await session.ListToolsAsync(timeout.Token);
        Assert.Equal(2, tools.Count);
        Assert.Equal(new AgentTool("ls", "R", "list files", false), tools[0]);
        Assert.Equal(new AgentTool("edit", "W", "write files", true), tools[1]);
        Assert.Equal(new Wire.ListToolsRequest(), Assert.Single(lists));
        Assert.Equal([ListToolsPath], paths);
        AssertSingleTimeout(listTimeouts, minimumMilliseconds: 2_000);
        Assert.Empty(invokeTimeouts);
    }

    [Fact]
    public async Task InvokeToolSendsExactlyOneInvokeAfterTheTierLookup()
    {
        script.ListReply = new Wire.ListToolsResponse
        { Tools = { new Wire.BuiltinTool { Name = "echo", Permission = "R", Description = "echo" } } };
        script.InvokeReply = new Wire.InvokeToolResponse { ResultType = "text", Text = "done" };
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var result = await session.InvokeToolAsync("echo", "{\"message\":\"hi\"}", timeout.Token);

        Assert.Equal(new ToolResult("text", "done", "", "", false, "", ""), result);
        Assert.Equal(new Wire.InvokeToolRequest { Name = "echo", ArgsJson = "{\"message\":\"hi\"}" }, Assert.Single(invokes));
        Assert.Single(lists);
        Assert.Empty(permissions);
        Assert.Equal([ListToolsPath, InvokeToolPath], paths);
        AssertSingleTimeout(invokeTimeouts, minimumMilliseconds: 59_000);
    }

    [Theory]
    [InlineData("", "{}")]
    [InlineData(" ", "{}")]
    [InlineData("{\"path\":\".\"}", "{\"path\":\".\"}")]
    public async Task BlankArgsDefaultToEmptyObjectOnTheWire(string argsJson, string expected)
    {
        script.ListReply = new Wire.ListToolsResponse
        { Tools = { new Wire.BuiltinTool { Name = "ls", Permission = "", Description = "list files" } } };
        script.InvokeReply = new Wire.InvokeToolResponse { ResultType = "text", Text = "ok" };
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        await session.InvokeToolAsync("ls", argsJson, timeout.Token);

        Assert.Equal(new Wire.InvokeToolRequest { Name = "ls", ArgsJson = expected }, Assert.Single(invokes));
        Assert.Empty(permissions);
    }

    [Fact]
    public async Task AnUnknownToolInvokesDirectlyWithoutThePermissionCheck()
    {
        script.ListReply = new Wire.ListToolsResponse
        { Tools = { new Wire.BuiltinTool { Name = "ls", Permission = "R", Description = "list files" } } };
        script.InvokeReply = new Wire.InvokeToolResponse { ResultType = "text", Text = "ok" };
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        await session.InvokeToolAsync("no-such-tool", "", timeout.Token);

        Assert.Single(lists);
        Assert.Empty(permissions);
        Assert.Single(invokes);
        Assert.Equal([ListToolsPath, InvokeToolPath], paths);
    }

    [Theory]
    [InlineData("W")]
    [InlineData("X")]
    public async Task WriteTierToolsRefuseWithoutBypassModeBeforeAnyInvoke(string permission)
    {
        script.ListReply = new Wire.ListToolsResponse
        { Tools = { new Wire.BuiltinTool { Name = "edit", Permission = permission, Description = "edit" } } };
        script.PermissionMode = "strict";
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        // The coexistence refusal is a dedicated type derived from
        // InvalidOperationException; message asserts carry the real contract.
        var refusal = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            session.InvokeToolAsync("edit", "", timeout.Token));
        Assert.Equal(ToolRendering.BypassRefusal, refusal.Message);
        Assert.DoesNotContain("strict", refusal.Message);
        Assert.Single(lists);
        Assert.Single(permissions);
        Assert.Empty(invokes);
        Assert.Equal([ListToolsPath, PermissionPath], paths);
    }

    [Theory]
    [InlineData("W")]
    [InlineData("X")]
    public async Task WriteTierToolsInvokeWhenBypassModeIsActive(string permission)
    {
        script.ListReply = new Wire.ListToolsResponse
        { Tools = { new Wire.BuiltinTool { Name = "edit", Permission = permission, Description = "edit" } } };
        script.PermissionMode = "bypass";
        script.InvokeReply = new Wire.InvokeToolResponse { ResultType = "text", Text = "ok" };
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        await session.InvokeToolAsync("edit", "", timeout.Token);

        Assert.Equal(new Wire.InvokeToolRequest { Name = "edit", ArgsJson = "{}" }, Assert.Single(invokes));
        Assert.Single(permissions);
        Assert.Equal([ListToolsPath, PermissionPath, InvokeToolPath], paths);
        AssertSingleTimeout(invokeTimeouts, minimumMilliseconds: 59_000);
    }

    [Fact]
    public async Task FailedInvokesAreNotRetried()
    {
        script.ListReply = new Wire.ListToolsResponse
        { Tools = { new Wire.BuiltinTool { Name = "echo", Permission = "R", Description = "echo" } } };
        script.InvokeStatus = StatusCode.Unavailable;
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        await Assert.ThrowsAsync<RpcException>(() => session.InvokeToolAsync("echo", "", timeout.Token));
        // The failed call performed exactly one tier lookup and one invoke —
        // no silent retry inside the first call.
        Assert.Single(invokes);
        Assert.Single(lists);
        // A fresh invoke after the failure proves the failed call was not
        // silently retried inside the first one; each invoke is one wire call
        // plus one tier lookup.
        script.InvokeStatus = StatusCode.OK;
        script.InvokeReply = new Wire.InvokeToolResponse { ResultType = "text", Text = "ok" };
        var result = await session.InvokeToolAsync("echo", "", timeout.Token);
        Assert.Equal("ok", result.Text);

        Assert.Equal(2, invokes.Count);
        Assert.Equal(2, lists.Count);
    }

    [Fact]
    public async Task CoexistenceRefusalsSurfaceAsOneFixedMessage()
    {
        script.ListReply = new Wire.ListToolsResponse
        { Tools = { new Wire.BuiltinTool { Name = "echo", Permission = "R", Description = "echo" } } };
        script.InvokeStatus = StatusCode.FailedPrecondition;
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var refusal = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            session.InvokeToolAsync("echo", "", timeout.Token));
        Assert.Equal(ToolRendering.CoexistenceRefusal, refusal.Message);
        Assert.DoesNotContain("secret", refusal.Message);
        Assert.Single(invokes);
        Assert.Single(lists);
    }

    [Fact]
    public async Task ResponseErrorFieldFailuresRenderAsOneFixedWarningRow()
    {
        script.ListReply = new Wire.ListToolsResponse
        { Tools = { new Wire.BuiltinTool { Name = "echo", Permission = "R", Description = "echo" } } };
        script.InvokeReply = new Wire.InvokeToolResponse { ResultType = "text", Text = "secret-server-detail", Error = "secret-server-detail" };
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var result = await session.InvokeToolAsync("echo", "", timeout.Token);

        var (kind, text) = ToolRendering.ToolOutcome(result);
        Assert.Equal(TranscriptKind.Warning, kind);
        Assert.Equal("Tool failed.", text);
        Assert.DoesNotContain("secret", text);
    }

    [Fact]
    public async Task ViewerRefusesBeforeAnyRpc()
    {
        using var viewer = await AttachAsync("fixture-chat", timeout.Token, observe: true);

        var listRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            viewer.ListToolsAsync(timeout.Token));
        var invokeRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            viewer.InvokeToolAsync("echo", "", timeout.Token));
        Assert.Equal("Read-only viewer.", listRefusal.Message);
        Assert.Equal("Read-only viewer.", invokeRefusal.Message);
        Assert.Empty(lists);
        Assert.Empty(invokes);
        Assert.Empty(permissions);
        Assert.Empty(paths);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task BlankToolNamesAreRefusedWithoutAnRpc(string name)
    {
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => session.InvokeToolAsync(name, "{}", timeout.Token));
        Assert.Empty(lists);
        Assert.Empty(invokes);
        Assert.Empty(permissions);
        Assert.Empty(paths);
    }

    [Fact]
    public async Task PendingListToolsStopsOnCallerCancellationWithoutRetry()
    {
        script.ListHang = true;
        using var caller = new CancellationTokenSource();
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var pending = session.ListToolsAsync(caller.Token);
        while (lists.IsEmpty) await Task.Delay(50, timeout.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Single(lists);
        Assert.Equal([ListToolsPath], paths);
        AssertSingleTimeout(listTimeouts, minimumMilliseconds: 2_000);
    }

    [Fact]
    public async Task PendingInvokeStopsOnCallerCancellationWithoutRetry()
    {
        script.ListReply = new Wire.ListToolsResponse
        { Tools = { new Wire.BuiltinTool { Name = "echo", Permission = "R", Description = "echo" } } };
        script.InvokeHang = true;
        using var caller = new CancellationTokenSource();
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var pending = session.InvokeToolAsync("echo", "", caller.Token);
        while (invokes.IsEmpty) await Task.Delay(50, timeout.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Single(invokes);
        Assert.Single(lists);
        Assert.Empty(permissions);
        Assert.Equal([ListToolsPath, InvokeToolPath], paths);
    }

    [Fact]
    public void ToolListRenderingMirrorsTheTerminalTable()
    {
        var description = new string('d', 201);
        Assert.Equal("no tools registered.", ToolRendering.FormatToolList([]));
        Assert.Equal(
            "registered tools:\n\n| name | perm | description |\n| --- | --- | --- |\n" +
            "| echo | R | list files |\n" +
            "| ⚠ a|b | W | " + new string('d', 200) + "… |\n",
            ToolRendering.FormatToolList(
            [
                new AgentTool("echo", "R", "list files", false),
                new AgentTool("a|b", "W", description + "\ntail", true)
            ]));
    }

    [Fact]
    public void ToolResultRenderingFollowsTheTerminalRules()
    {
        Assert.Equal("_note_\n\n```\nhello\n```", ToolRendering.FormatToolResult(
            new ToolResult("text", "hello", "", "", false, "note", "")));
        Assert.Equal("```\nline\n```", ToolRendering.FormatToolResult(
            new ToolResult("text", "line\n", "", "", false, "", "")));
        Assert.Equal("```json\n{}\n```", ToolRendering.FormatToolResult(
            new ToolResult("json", "", "", "{}", false, "", "")));
        Assert.Equal(
            "| a | b | c |\n| --- | --- | --- |\n| 1 | x\\|y | <nil> |\n| <nil> | z | 3 |\n",
            ToolRendering.FormatToolResult(new ToolResult("rows", "", "[{\"a\":1,\"b\":\"x|y\"},{\"b\":\"z\",\"c\":3}]", "", false, "", "")));
        Assert.Equal("(no rows)", ToolRendering.FormatToolResult(
            new ToolResult("rows", "", "[]", "", false, "", "")));
        Assert.Equal("(rows parse error)", ToolRendering.FormatToolResult(
            new ToolResult("rows", "", "not-json", "", false, "", "")));
        Assert.Equal("(unknown result type: magic)", ToolRendering.FormatToolResult(
            new ToolResult("magic", "", "", "", false, "", "")));
        Assert.EndsWith("\n_(truncated)_", ToolRendering.FormatToolResult(
            new ToolResult("text", "hello", "", "", true, "", "")));
    }

    private async Task<AgentSession> AttachAsync(string conversation, CancellationToken token, bool observe)
    {
        var tokenFile = Path.Combine(root, $"token-{conversation}");
        var pinFile = Path.Combine(root, $"pin-{conversation}.json");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var writer = new StreamWriter(tokenFile, options))
            await writer.WriteAsync(new string('a', 64));
        await File.WriteAllTextAsync(pinFile, JsonSerializer.Serialize(new
        {
            Endpoint = address, TokenFile = tokenFile, Conversation = conversation, Epoch = "fixture-epoch",
            Identity = new { Host = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", Schema = 1, Store = "fixture-store" }
        }), token);
        return await AgentSession.AttachPinnedAsync(pinFile, token, observe);
    }

    private static void AssertSingleTimeout(ConcurrentQueue<string> timeouts, long minimumMilliseconds)
    {
        var value = Assert.Single(timeouts);
        Assert.NotEmpty(value);
        var scale = value[^1] switch { 'S' => 1000, 'm' => 1, 'M' => 60_000, _ => throw new FormatException() };
        var milliseconds = scale * long.Parse(value.AsSpan(0, value.Length - 1), CultureInfo.InvariantCulture);
        Assert.InRange(milliseconds, minimumMilliseconds, minimumMilliseconds + 1000);
    }

    private static async Task WriteMessageAsync(HttpResponse response, IMessage message, CancellationToken token)
    {
        var payload = message.ToByteArray();
        var header = new byte[5]; // Uncompressed flag followed by big-endian message length.
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);
        await response.Body.WriteAsync(header, token);
        await response.Body.WriteAsync(payload, token);
    }

    private static async Task WriteUnaryAsync(HttpResponse response, IMessage message, CancellationToken token)
    {
        await WriteMessageAsync(response, message, token);
        response.AppendTrailer("grpc-status", "0");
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
}
