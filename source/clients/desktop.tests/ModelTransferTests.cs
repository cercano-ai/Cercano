using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class ModelTransferTests
{
    private const string Download = "/agent.Agent/DownloadRuntimeModel";
    private const string Cancel = "/agent.Agent/CancelRuntimeModelDownload";
    private const string Delete = "/agent.Agent/DeleteRuntimeModel";
    private const string PrivateDetail = "fixture-private-detail";

    private static Wire.RuntimeModel Model() => new()
    {
        Runtime = "fixture-runtime", Id = "fixture-model",
        CatalogId = "fixture-catalog-id", CatalogSource = "fixture-catalog-source"
    };

    [Theory]
    [InlineData(ModelAction.Download, Download, true, "", "0", true)]
    [InlineData(ModelAction.Cancel, Cancel, true, "", "0", true)]
    [InlineData(ModelAction.Delete, Delete, true, "", "0", true)]
    [InlineData(ModelAction.Download, Download, false, "", "0", false)]
    [InlineData(ModelAction.Cancel, Cancel, true, PrivateDetail, "0", false)]
    [InlineData(ModelAction.Delete, Delete, true, "", "14", false)]
    [InlineData(ModelAction.Download, Download, true, "", "12", false)]
    public async Task SendsExactlyOneMatchingRpc(ModelAction action, string path, bool ok,
        string error, string status, bool expected)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var calls = new ConcurrentQueue<Call>();
        IMessage reply = action switch
        {
            ModelAction.Download => new Wire.DownloadRuntimeModelResponse { Ok = ok, Error = error },
            ModelAction.Cancel => new Wire.CancelRuntimeModelDownloadResponse { Ok = ok, Error = error },
            _ => new Wire.DeleteRuntimeModelResponse { Ok = ok, Error = error }
        };
        await using var app = await StartAsync(calls, ctx => ReplyAsync(ctx, reply, status), timeout.Token);
        var address = AddressOf(app);
        using var session = await AgentSession.AttachAsync(address, timeout.Token);
        IModelTransfer transfer = session;
        Assert.Equal(address, transfer.Address);

        var model = Model();
        Assert.Equal(expected, await transfer.TransferAsync(action, model, timeout.Token));

        var call = Assert.Single(calls);
        Assert.Equal(path, call.Path);
        IMessage request = action switch
        {
            ModelAction.Download => new Wire.DownloadRuntimeModelRequest
            {
                Runtime = model.Runtime, ModelId = model.Id,
                CatalogId = model.CatalogId, CatalogSource = model.CatalogSource
            },
            ModelAction.Cancel => new Wire.CancelRuntimeModelDownloadRequest { Runtime = model.Runtime, ModelId = model.Id },
            _ => new Wire.DeleteRuntimeModelRequest { Runtime = model.Runtime, ModelId = model.Id }
        };
        Assert.Equal(request, request.Descriptor.Parser.ParseFrom(call.Payload));
        Assert.InRange(TimeoutMilliseconds(call.Timeout), 10_000d, 15_100d);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelsThePendingWireCallWithoutRetry(bool closeSession)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var caller = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new ConcurrentQueue<Call>();
        await using var app = await StartAsync(calls, async ctx =>
        {
            using var registration = ctx.RequestAborted.Register(() => aborted.TrySetResult());
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
        }, timeout.Token);
        using var session = await AgentSession.AttachAsync(AddressOf(app), timeout.Token);

        var pending = session.TransferAsync(ModelAction.Download, Model(), caller.Token);
        await started.Task.WaitAsync(timeout.Token);
        if (closeSession) session.Dispose();
        else caller.Cancel();

        Assert.False(await pending.WaitAsync(timeout.Token));
        await aborted.Task.WaitAsync(timeout.Token);
        Assert.Equal(Download, Assert.Single(calls).Path);
    }

    [Fact]
    public async Task ViewerCannotSendAnyTransferRpc()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var identity = new Wire.GetDevelopmentHostIdentityResponse
        {
            HostInstance = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", SchemaVersion = 1
        };
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, viewer: new(identity));
        var root = Directory.CreateTempSubdirectory("model-transfer-fixture-");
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

            using var session = await AgentSession.AttachPinnedAsync(pinFile, timeout.Token, observe: true);
            var attachCalls = agent.Calls.ToArray();
            foreach (var action in Enum.GetValues<ModelAction>())
                await Assert.ThrowsAsync<InvalidOperationException>(() => session.TransferAsync(action, Model(), timeout.Token));
            Assert.Equal(attachCalls, agent.Calls.ToArray());
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed record Call(string Path, string Timeout, byte[] Payload);

    private static async Task<WebApplication> StartAsync(ConcurrentQueue<Call> calls,
        RequestDelegate handle, CancellationToken token)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0,
            listener => listener.Protocols = HttpProtocols.Http2));
        var app = builder.Build();
        app.Run(async ctx =>
        {
            ctx.Response.ContentType = "application/grpc";
            using var body = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(body, ctx.RequestAborted);
            var frame = body.ToArray();
            Assert.True(frame.Length >= 5);
            Assert.Equal(0, frame[0]);
            Assert.Equal(frame.Length - 5, BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(1, 4)));
            var path = ctx.Request.Path.Value!;
            calls.Enqueue(new(path, ctx.Request.Headers["grpc-timeout"].ToString(), frame[5..]));
            if (path is Download or Cancel or Delete) await handle(ctx);
            else ctx.Response.Headers["grpc-status"] = "12";
        });
        try { await app.StartAsync(token); return app; }
        catch { await app.DisposeAsync(); throw; }
    }

    private static async Task ReplyAsync(HttpContext ctx, IMessage reply, string status)
    {
        if (status != "0")
        {
            ctx.Response.Headers["grpc-status"] = status;
            ctx.Response.Headers["grpc-message"] = PrivateDetail;
            return;
        }
        var payload = reply.ToByteArray();
        var frame = new byte[payload.Length + 5];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), payload.Length);
        payload.CopyTo(frame, 5);
        await ctx.Response.Body.WriteAsync(frame, ctx.RequestAborted);
        ctx.Response.AppendTrailer("grpc-status", status);
    }

    private static double TimeoutMilliseconds(string header)
    {
        Assert.True(header.Length >= 2, "Expected a grpc-timeout header.");
        var units = double.Parse(header.AsSpan(0, header.Length - 1), CultureInfo.InvariantCulture);
        return units * (header[^1] switch
        {
            'H' => 3_600_000d, 'M' => 60_000d, 'S' => 1_000d,
            'm' => 1d, 'u' => 0.001d, 'n' => 0.000001d,
            _ => throw new FormatException("Unknown grpc-timeout unit.")
        });
    }

    private static string AddressOf(WebApplication app) => new Uri(app.Services.GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Authority;
}
