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
public sealed class CloudModelCatalogSessionTests
{
    private const string CatalogPath = "/agent.Agent/ListCloudProfileModels";
    private const string Profile = "MiXeD Case Profile";
    private const string PrivateDetail = "fixture-private-detail";

    [Fact]
    public async Task MapsTheCatalogWithoutRetrying()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var requests = new ConcurrentQueue<Wire.ListCloudProfileModelsRequest>();
        var paths = new ConcurrentQueue<string>();
        var timeouts = new ConcurrentQueue<string>();
        await using var app = await StartFixtureAsync(requests, paths, timeouts, async ctx =>
        {
            var withMetadata = new Wire.CatalogMetadata
            {
                DisplayName = "Catalog Name", ContextLength = 200000,
                Chat = Wire.CatalogCapability.Supported, Tools = Wire.CatalogCapability.Unsupported,
                Vision = Wire.CatalogCapability.Unknown, Reasoning = Wire.CatalogCapability.Supported,
                Deprecated = true, RetirementAt = "2030-01-01T00:00:00Z", ReplacedBy = "successor-model",
                PriceIn = 3_000_000, PriceOut = 15_000_000,
            };
            withMetadata.Aliases.Add("alias-1");
            withMetadata.Aliases.Add("alias-2");
            var freeMetadata = new Wire.CatalogMetadata();
            freeMetadata.PriceIn = 0;
            var payload = new Wire.ListCloudProfileModelsResponse
            {
                Models =
                {
                    new Wire.CloudModelInfo { Id = "fixture-model", DisplayName = "Fixture Model", Metadata = withMetadata },
                    new Wire.CloudModelInfo { Id = "bare-id", DisplayName = "Bare Model" },
                    new Wire.CloudModelInfo { Id = "free-id", DisplayName = "Free Model", Metadata = freeMetadata },
                },
            }.ToByteArray();
            var header = new byte[5];
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);
            await ctx.Response.Body.WriteAsync(header, ctx.RequestAborted);
            await ctx.Response.Body.WriteAsync(payload, ctx.RequestAborted);
            ctx.Response.AppendTrailer("grpc-status", "0");
        }, timeout.Token);
        using var session = await AttachAsync(app, timeout.Token);
        ICloudModelCatalogSession catalog = session;

        var result = await catalog.ModelsAsync(Profile, timeout.Token);
        Assert.False(result.Failed);
        Assert.Equal(3, result.Models.Count);
        var rich = result.Models[0];
        Assert.Equal("fixture-model", rich.Id);
        Assert.Equal("Fixture Model", rich.DisplayName);
        Assert.Equal(200000, rich.ContextLength);
        Assert.Equal(CloudModelCapability.Supported, rich.Chat);
        Assert.Equal(CloudModelCapability.Unsupported, rich.Tools);
        Assert.Equal(CloudModelCapability.Unknown, rich.Vision);
        Assert.Equal(CloudModelCapability.Supported, rich.Reasoning);
        Assert.Equal(["alias-1", "alias-2"], rich.Aliases);
        Assert.True(rich.Deprecated);
        Assert.Equal("2030-01-01T00:00:00Z", rich.RetirementAt);
        Assert.Equal("successor-model", rich.ReplacedBy);
        Assert.Equal(3_000_000L, rich.PriceIn);
        Assert.Equal(15_000_000L, rich.PriceOut);
        var bare = result.Models[1];
        Assert.Equal("bare-id", bare.Id);
        Assert.Equal(0, bare.ContextLength);
        Assert.Equal(CloudModelCapability.Unknown, bare.Chat);
        Assert.Equal(CloudModelCapability.Unknown, bare.Tools);
        Assert.Equal(CloudModelCapability.Unknown, bare.Vision);
        Assert.Equal(CloudModelCapability.Unknown, bare.Reasoning);
        Assert.Empty(bare.Aliases);
        Assert.False(bare.Deprecated);
        Assert.Empty(bare.RetirementAt);
        Assert.Empty(bare.ReplacedBy);
        Assert.Null(bare.PriceIn);
        Assert.Null(bare.PriceOut);
        var free = result.Models[2];
        Assert.Equal(0L, free.PriceIn);
        Assert.Null(free.PriceOut);
        Assert.Equal(new Wire.ListCloudProfileModelsRequest { ProfileName = Profile }, Assert.Single(requests));
        Assert.Equal(CatalogPath, Assert.Single(paths));
        // The terminal gives ListCloudProfileModels a twelve-second budget
        // (source/clients/cli/internal/ui/cloud_catalog_picker.go:184); mirror it exactly.
        AssertDeadline(timeouts);
    }

    [Fact]
    public async Task ResponseErrorYieldsAFixedFailureWithoutEchoingTheAgent()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var requests = new ConcurrentQueue<Wire.ListCloudProfileModelsRequest>();
        var paths = new ConcurrentQueue<string>();
        var timeouts = new ConcurrentQueue<string>();
        await using var app = await StartFixtureAsync(requests, paths, timeouts, async ctx =>
        {
            var payload = new Wire.ListCloudProfileModelsResponse { Error = PrivateDetail }.ToByteArray();
            var header = new byte[5];
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);
            await ctx.Response.Body.WriteAsync(header, ctx.RequestAborted);
            await ctx.Response.Body.WriteAsync(payload, ctx.RequestAborted);
            ctx.Response.AppendTrailer("grpc-status", "0");
        }, timeout.Token);
        using var session = await AttachAsync(app, timeout.Token);
        ICloudModelCatalogSession catalog = session;

        var result = await catalog.ModelsAsync(Profile, timeout.Token);
        Assert.True(result.Failed);
        Assert.Empty(result.Models);
        Assert.DoesNotContain(PrivateDetail, result.ToString(), StringComparison.Ordinal);
        Assert.Equal(new Wire.ListCloudProfileModelsRequest { ProfileName = Profile }, Assert.Single(requests));
        Assert.Equal(CatalogPath, Assert.Single(paths));
        AssertDeadline(timeouts);
    }

    [Fact]
    public async Task RpcFailureYieldsAFixedFailureWithoutRetrying()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var requests = new ConcurrentQueue<Wire.ListCloudProfileModelsRequest>();
        var paths = new ConcurrentQueue<string>();
        var timeouts = new ConcurrentQueue<string>();
        await using var app = await StartFixtureAsync(requests, paths, timeouts, ctx =>
        {
            // OK without a unary response body: the call fails with the agent's detail.
            ctx.Response.Headers["grpc-message"] = PrivateDetail;
            ctx.Response.AppendTrailer("grpc-status", "14");
            return Task.CompletedTask;
        }, timeout.Token);
        using var session = await AttachAsync(app, timeout.Token);
        ICloudModelCatalogSession catalog = session;

        var result = await catalog.ModelsAsync(Profile, timeout.Token);
        Assert.True(result.Failed);
        Assert.Empty(result.Models);
        Assert.DoesNotContain(PrivateDetail, result.ToString(), StringComparison.Ordinal);
        Assert.Equal(new Wire.ListCloudProfileModelsRequest { ProfileName = Profile }, Assert.Single(requests));
        Assert.Equal(CatalogPath, Assert.Single(paths));
        Assert.Single(timeouts);
    }

    [Fact]
    public async Task CancellingTheCallerStopsTheCallWithoutRetryAndNeverEchoesTheAgent()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var caller = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new ConcurrentQueue<Wire.ListCloudProfileModelsRequest>();
        var paths = new ConcurrentQueue<string>();
        var timeouts = new ConcurrentQueue<string>();
        await using var app = await StartFixtureAsync(requests, paths, timeouts, async ctx =>
        {
            started.TrySetResult();
            ctx.Response.Headers["grpc-message"] = PrivateDetail;
            try { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
        }, timeout.Token);
        using var session = await AttachAsync(app, timeout.Token);
        ICloudModelCatalogSession catalog = session;

        var pending = catalog.ModelsAsync(Profile, caller.Token);
        await started.Task.WaitAsync(timeout.Token);
        caller.Cancel();
        var failure = await Assert.ThrowsAsync<OperationCanceledException>(() => pending.WaitAsync(timeout.Token));
        Assert.DoesNotContain(PrivateDetail, failure.ToString());
        Assert.Equal(Profile, Assert.Single(requests).ProfileName);
        Assert.Equal(CatalogPath, Assert.Single(paths));
        Assert.Single(timeouts);
    }

    [Fact]
    public async Task RejectsBlankProfilesWithoutSendingAnRpc()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        ICloudModelCatalogSession catalog = session;

        foreach (var profile in new[] { "", " \t" })
            await Assert.ThrowsAsync<ArgumentException>(() => catalog.ModelsAsync(profile, timeout.Token));
        Assert.Empty(agent.Calls);
    }

    private sealed class UnixPinFactAttribute : FactAttribute
    {
        public UnixPinFactAttribute()
        {
            if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
                Skip = "Pinned sessions require private Unix token files on macOS or Linux.";
        }
    }

    [UnixPinFact]
    public async Task RejectsViewersWithoutSendingAnRpc()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var identity = new Wire.GetDevelopmentHostIdentityResponse
        {
            HostInstance = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", SchemaVersion = 1
        };
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, viewer: new(identity));
        var root = Directory.CreateTempSubdirectory("cloud-catalog-fixture-");
        try
        {
            var tokenFile = Path.Combine(root.FullName, "token");
            var pinFile = Path.Combine(root.FullName, "selection.json");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var writer = new StreamWriter(tokenFile, options))
                await writer.WriteAsync(new string('a', 64));
            await File.WriteAllTextAsync(pinFile, JsonSerializer.Serialize(new
            {
                Endpoint = agent.Address, TokenFile = tokenFile, Conversation = "fixture-chat", Epoch = "fixture-epoch",
                Identity = new { Host = identity.HostInstance, identity.Build, identity.Contract, Schema = identity.SchemaVersion, Store = "fixture-store" }
            }), timeout.Token);

            using var session = await AgentSession.AttachPinnedAsync(pinFile, timeout.Token, observe: true);
            var attachCalls = agent.Calls.ToArray();
            var failure = await Record.ExceptionAsync(() =>
                ((ICloudModelCatalogSession)session).ModelsAsync(Profile, timeout.Token));
            Assert.IsType<InvalidOperationException>(failure);
            Assert.Equal("Read-only viewer.", failure!.Message);
            Assert.Equal(attachCalls, agent.Calls.ToArray());
        }
        finally { root.Delete(recursive: true); }
    }

    // grpc-timeout encodes the remaining budget with a unit suffix; accept the
    // seconds and millisecond spellings and require the twelve-second window.
    private static void AssertDeadline(ConcurrentQueue<string> timeouts)
    {
        var value = Assert.Single(timeouts);
        Assert.True(value.Length >= 2, $"Unexpected grpc-timeout: {value}");
        var scale = value[^1] switch
        {
            'S' => 1000,
            'm' => 1,
            _ => throw new Xunit.Sdk.XunitException($"Unexpected grpc-timeout unit: {value}"),
        };
        var budget = long.Parse(value[..^1], CultureInfo.InvariantCulture) * scale;
        Assert.InRange(budget, 11000, 12000);
    }

    private static async Task<WebApplication> StartFixtureAsync(ConcurrentQueue<Wire.ListCloudProfileModelsRequest> requests,
        ConcurrentQueue<string> paths, ConcurrentQueue<string> timeouts, RequestDelegate handleCatalog, CancellationToken token)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listener => listener.Protocols = HttpProtocols.Http2));
        var app = builder.Build();
        app.Run(async ctx =>
        {
            ctx.Response.ContentType = "application/grpc";
            if (ctx.Request.Path != CatalogPath)
            {
                ctx.Response.Headers["grpc-status"] = "12";
                return;
            }
            paths.Enqueue(ctx.Request.Path.Value!);
            timeouts.Enqueue(ctx.Request.Headers["grpc-timeout"].ToString());
            using var body = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(body, ctx.RequestAborted);
            var frame = body.ToArray();
            Assert.True(frame.Length >= 5);
            Assert.Equal(0, frame[0]);
            Assert.Equal(frame.Length - 5, BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(1, 4)));
            requests.Enqueue(Wire.ListCloudProfileModelsRequest.Parser.ParseFrom(frame[5..]));
            await handleCatalog(ctx);
        });
        try { await app.StartAsync(token); return app; }
        catch { await app.DisposeAsync(); throw; }
    }

    private static Task<AgentSession> AttachAsync(WebApplication app, CancellationToken token) =>
        AgentSession.AttachAsync(new Uri(app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Authority, token);
}
