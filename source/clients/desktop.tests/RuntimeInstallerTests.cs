using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class RuntimeInstallerTests
{
    private const string InstallPath = "/agent.Agent/InstallOpenRuntime";
    private static Wire.InstallProgress Line(string text = "fixture output") => new() { Line = text };
    private static Wire.InstallProgress Success() => new() { Done = true, Ok = true };

    [Theory]
    [InlineData("success", true, 3)]
    [InlineData("terminal-only", true, 0)]
    [InlineData("empty", false, 0)]
    [InlineData("missing-terminal", false, 1)]
    [InlineData("failed-terminal", false, 1)]
    [InlineData("success-with-error", false, 0)]
    [InlineData("terminal-with-line", false, 0)]
    [InlineData("nonterminal-with-ok", false, 0)]
    [InlineData("nonterminal-with-error", false, 0)]
    [InlineData("duplicate-terminal", false, 0)]
    [InlineData("late-line", false, 0)]
    [InlineData("malformed-protobuf", false, 0)]
    [InlineData("missing-status", false, 0)]
    [InlineData("trailer-error", false, 0)]
    [InlineData("unavailable", false, 0)]
    public async Task RequiresOneSuccessfulTerminalAndCleanEof(string scenario, bool expected, int lines)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var calls = new ConcurrentQueue<(string Path, string Runtime)>();
        await using var app = await StartAsync(calls, async ctx =>
        {
            Wire.InstallProgress[] frames = scenario switch
            {
                "success" => [Line(), Line(""), Line("fixture stderr"), Success()],
                "missing-terminal" => [Line()],
                "failed-terminal" => [Line(), new() { Done = true, Error = "fixture failure" }],
                "success-with-error" => [new() { Done = true, Ok = true, Error = "fixture failure" }],
                "terminal-with-line" => [new() { Done = true, Ok = true, Line = "fixture output" }],
                "nonterminal-with-ok" => [new() { Ok = true }],
                "nonterminal-with-error" => [new() { Error = "fixture failure" }],
                "duplicate-terminal" => [Success(), Success()],
                "late-line" => [Success(), Line()],
                "terminal-only" or "malformed-protobuf" or "missing-status" or "trailer-error" => [Success()],
                _ => []
            };
            if (scenario is "empty" or "unavailable")
            {
                ctx.Response.Headers["grpc-status"] = scenario == "empty" ? "0" : "14";
                return;
            }
            foreach (var frame in frames) await WriteFrameAsync(ctx, frame.ToByteArray());
            if (scenario == "malformed-protobuf")
                await WriteFrameAsync(ctx, [0x0a]); // String tag without a length.
            if (scenario != "missing-status")
                ctx.Response.AppendTrailer("grpc-status", scenario == "trailer-error" ? "14" : "0");
        }, timeout.Token);
        var address = AddressOf(app);
        using var session = await AgentSession.AttachAsync(address, timeout.Token);
        IRuntimeInstaller installer = session;
        var progress = new LineCounts();

        Assert.Equal(address, installer.Address);
        Assert.Equal(expected, await installer.InstallLlamaAsync(progress, timeout.Token));
        Assert.Equal(Enumerable.Range(1, lines).ToArray(), progress.Values.ToArray());
        Assert.Equal((InstallPath, "llama_server"), Assert.Single(calls));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCancellationPropagatesAndSessionClosingReturnsFalse(bool closeSession)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var caller = new CancellationTokenSource();
        var calls = new ConcurrentQueue<(string Path, string Runtime)>();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await StartAsync(calls, async ctx =>
        {
            using var registration = ctx.RequestAborted.Register(() => aborted.TrySetResult());
            await WriteFrameAsync(ctx, Line().ToByteArray());
            await WriteFrameAsync(ctx, Success().ToByteArray());
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            sent.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
        }, timeout.Token);
        using var session = await AgentSession.AttachAsync(AddressOf(app), timeout.Token);
        var progress = new LineCounts();
        var pending = session.InstallLlamaAsync(progress, caller.Token);
        await sent.Task.WaitAsync(timeout.Token);
        await progress.First.Task.WaitAsync(timeout.Token);
        Assert.False(pending.IsCompleted);

        if (closeSession)
        {
            session.Dispose();
            Assert.False(await pending.WaitAsync(timeout.Token));
        }
        else
        {
            caller.Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(timeout.Token));
            Assert.Equal(caller.Token, error.CancellationToken);
        }
        await aborted.Task.WaitAsync(timeout.Token);
        Assert.Equal(1, Assert.Single(progress.Values));
        Assert.Equal((InstallPath, "llama_server"), Assert.Single(calls));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PinnedSessionsAndViewersCannotStartInstall(bool observe)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var identity = new Wire.GetDevelopmentHostIdentityResponse
        {
            HostInstance = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", SchemaVersion = 1
        };
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, viewer: new(identity));
        var root = Directory.CreateTempSubdirectory("runtime-installer-fixture-");
        try
        {
            var tokenFile = Path.Combine(root.FullName, "token");
            var pinFile = Path.Combine(root.FullName, "selection.json");
            using (var writer = new StreamWriter(tokenFile, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
                await writer.WriteAsync(new string('a', 64));
            await File.WriteAllTextAsync(pinFile, JsonSerializer.Serialize(new
            {
                Endpoint = agent.Address, TokenFile = tokenFile, Conversation = "fixture-chat", Epoch = "fixture-epoch",
                Identity = new { Host = identity.HostInstance, identity.Build, identity.Contract, Schema = 1, Store = "fixture-store" }
            }), timeout.Token);

            using var session = await AgentSession.AttachPinnedAsync(pinFile, timeout.Token, observe: observe);
            var attachCalls = agent.Calls.ToArray();
            var progress = new LineCounts();
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.InstallLlamaAsync(progress, timeout.Token));
            Assert.Equal(attachCalls, agent.Calls.ToArray());
            Assert.Empty(progress.Values);
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class LineCounts : IProgress<int>
    {
        public ConcurrentQueue<int> Values { get; } = new();
        public TaskCompletionSource First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Report(int value)
        {
            Values.Enqueue(value);
            First.TrySetResult();
        }
    }

    private static async Task<WebApplication> StartAsync(ConcurrentQueue<(string Path, string Runtime)> calls,
        RequestDelegate handle, CancellationToken token)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            listener => listener.Protocols = HttpProtocols.Http2));
        var app = builder.Build();
        app.Run(async ctx =>
        {
            ctx.Response.ContentType = "application/grpc";
            var path = ctx.Request.Path.Value!;
            if (path != InstallPath)
            {
                calls.Enqueue((path, ""));
                ctx.Response.Headers["grpc-status"] = "12";
                return;
            }

            using var body = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(body, ctx.RequestAborted);
            var frame = body.ToArray();
            Assert.True(frame.Length >= 5);
            Assert.Equal(0, frame[0]);
            Assert.Equal(frame.Length - 5, BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(1, 4)));
            var request = Wire.InstallOpenRuntimeRequest.Parser.ParseFrom(frame[5..]);
            calls.Enqueue((path, request.Runtime));
            await handle(ctx);
        });
        try { await app.StartAsync(token); return app; }
        catch { await app.DisposeAsync(); throw; }
    }

    private static async Task WriteFrameAsync(HttpContext ctx, byte[] payload)
    {
        var frame = new byte[5 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1, 4), payload.Length);
        payload.CopyTo(frame, 5);
        await ctx.Response.Body.WriteAsync(frame, ctx.RequestAborted);
    }

    private static string AddressOf(WebApplication app) => new Uri(app.Urls.Single()).Authority;
}
