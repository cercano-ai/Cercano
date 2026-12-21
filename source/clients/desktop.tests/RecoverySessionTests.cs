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
using Microsoft.Extensions.Logging;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class RecoverySessionTests : IAsyncLifetime
{
    private const string Resume = "/agent.Agent/LifecycleResume";
    private readonly AgentSessionTests.CredentialEnvironment environment = new("1");
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private readonly ConcurrentQueue<(string Path, string Connection, IHeaderDictionary Headers)> calls = new();
    private readonly ConcurrentQueue<Wire.LifecycleControlRequest> resumes = new();
    private readonly Wire.LifecycleIdentity requester = new() { Host = "requester", Contract = "contract", Schema = 1, Build = "a" };
    private readonly Wire.LifecycleRecoverySelection target = new();
    private readonly Wire.LifecycleControlResponse first = new(), second = new();
    private LoopbackAgent source = null!;
    private WebApplication destination = null!;
    private AgentSession session = null!;
    private string Publication => Path.Combine(root, "current-target.json");
    const string Takeover = "cercano-takeover-terminal";
    private string? conflict;
    private bool policy = true, unavailable;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
        destination = builder.Build();
        destination.Run(HandleAsync);
        await destination.StartAsync(timeout.Token);
        source = await LoopbackAgent.StartAsync(timeout.Token, true, viewer: new(new()
            { HostInstance = requester.Host, Contract = requester.Contract, SchemaVersion = requester.Schema }));
        requester.Store = Path.Combine(root, "store");
        var selection = Path.Combine(root, "owner.json");
        File.WriteAllText(selection, JsonSerializer.Serialize(new { Identity = requester, Endpoint = source.Address,
            TokenFile = Secret('a'), Conversation = "existing", Epoch = "current" }));
        session = await AgentSession.AttachPinnedAsync(selection, timeout.Token);
        Environment.SetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS", "0"); // inherited isolation still applies
        target.Identity = requester.Clone();
        target.Identity.Host = "latest";
        target.Identity.Build = "b";
        target.Endpoint = new Uri(destination.Urls.Single()).Authority;
        target.TokenFile = Secret('b');
        File.WriteAllText(Publication, JsonSerializer.Serialize(new { target.Identity, target.Endpoint, target.TokenFile,
            Conversation = "unrelated", Epoch = "unrelated", LaunchOperation = "never deliver" }));
        var old = requester.Clone();
        old.Host = "old";
        first.Identity = target.Identity.Clone();
        first.ConfirmationRequired = true;
        first.OriginalRecovery = new()
        {
            Selection = target.Clone(), Challenge = "nonce", Operation = new()
            {
                Source = old, Target = old.Clone(), Destination = target.Identity.Clone(), HandoverId = "operation",
                LegacyProcessIdentity = "process", Owner = new() { Conversation = "chat", Host = old.Host, Epoch = "old-epoch" }
            }
        };
        second.Identity = target.Identity.Clone();
        second.Ready = second.CurrentOwner = true;
        second.OperationId = "operation";
        second.Owner = new() { Conversation = "chat", Host = "latest", Epoch = "new" };
        second.OriginalRecovery = first.OriginalRecovery.Clone();
        second.OriginalRecovery.Challenge = "";
    }

    private string Secret(char value)
    {
        var path = Path.Combine(root, value.ToString());
        File.WriteAllText(path, new string(value, 64));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead);
        return path;
    }

    public async Task DisposeAsync()
    {
        environment.Dispose();
        session.Dispose();
        await source.DisposeAsync();
        await destination.StopAsync(timeout.Token);
        await destination.DisposeAsync();
        timeout.Dispose();
        Directory.Delete(root, true);
    }

    private async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var token = context.RequestAborted;
        using var body = new MemoryStream();
        await request.Body.CopyToAsync(body, token);
        calls.Enqueue((request.Path.Value!, context.Connection.Id, new HeaderDictionary(request.Headers.ToDictionary())));
        response.ContentType = "application/grpc";
        IMessage reply;
        switch (request.Path.Value)
        {
            case LoopbackAgent.PolicyPath:
                reply = new Wire.GetCredentialPolicyResponse { CredentialsDisabled = policy };
                break;
            case Resume:
                var control = Wire.LifecycleControlRequest.Parser.ParseFrom(body.ToArray()[5..]);
                resumes.Enqueue(control);
                if (unavailable && control.ConfirmOriginalRecovery)
                {
                    response.Headers["grpc-status"] = "14";
                    return;
                }
                reply = control.ConfirmOriginalRecovery ? second : first;
                break;
            case LoopbackAgent.IdentityPath:
                reply = new Wire.GetDevelopmentHostIdentityResponse { HostInstance = "latest", Contract = "contract", SchemaVersion = 1 };
                break;
            case LoopbackAgent.RetainedPath:
                reply = new Wire.CheckRetainedSessionResponse { State = Wire.RetainedSessionState.Retained };
                break;
            case LoopbackAgent.OwnerAttach:
                if (conflict != null && (conflict == "changed" || !request.Headers.ContainsKey(Takeover)))
                {
                    var info = new Google.Rpc.ErrorInfo { Reason = conflict == "other" ? "OTHER" : "CONVERSATION_CLIENT_ATTACHED" };
                    info.Metadata["terminal"] = request.Headers.ContainsKey(Takeover) ? "replacement" : "original";
                    var status = new Google.Rpc.Status { Code = 6, Details = { Google.Protobuf.WellKnownTypes.Any.Pack(info) } };
                    response.Headers["grpc-status"] = "6";
                    response.Headers["grpc-status-details-bin"] = Convert.ToBase64String(status.ToByteArray());
                    return;
                }
                response.Headers["cercano-terminal-attached"] = "true";
                await response.Body.FlushAsync(token);
                await Task.Delay(Timeout.Infinite, token);
                return;
            default: throw new InvalidOperationException();
        }
        var frame = new byte[5 + reply.CalculateSize()];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), frame.Length - 5);
        reply.WriteTo(frame.AsSpan(5));
        await response.Body.WriteAsync(frame, token);
        response.AppendTrailer("grpc-status", "0");
    }

    private Task<AgentSession> Open(Func<RecoveryWarning, Task<bool>>? confirm = null) =>
        session.ReopenAsync("chat", confirm ?? (_ => throw new Xunit.Sdk.XunitException("Unexpected prompt")), timeout.Token);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BindsNewTerminalOnPublishedDestination(bool recovery)
    {
        if (!recovery)
        {
            first.OriginalRecovery = null;
            first.ConfirmationRequired = false;
            first.Owner = second.Owner;
            first.Ready = true;
        }
        int prompts = 0;
        using var reopened = await Open(w =>
        {
            Assert.Equal(new RecoveryWarning("chat", "old", "old-epoch", "operation", "latest"), w);
            prompts++;
            return Task.FromResult(true);
        });
        Assert.Equal(recovery ? 1 : 0, prompts);
        Assert.Equal(target.Endpoint, reopened.Address);
        Assert.NotNull(reopened.Observer);
        Assert.NotNull(session.Observer);
        var expected = new Wire.LifecycleControlRequest { Target = target.Identity, Requester = requester,
            Owner = new() { Conversation = "chat" }, DestinationEndpoint = target.Endpoint };
        Assert.Equal(expected, resumes.First());
        Assert.Equal(prompts + 1, resumes.Count);
        if (recovery)
        {
            expected.DestinationEndpoint = "";
            expected.RecoveryChallenge = "nonce";
            expected.ConfirmOriginalRecovery = true;
            Assert.Equal(expected, resumes.Last());
        }
        var connections = calls.GroupBy(c => c.Connection).ToArray();
        Assert.Equal(prompts + 2, connections.Length);
        Assert.All(calls, c =>
        {
            Assert.Equal("latest", c.Headers["x-cercano-development-host"].ToString());
            Assert.Equal(new string('b', 64), c.Headers["x-cercano-development-token"].ToString());
        });
        foreach (var channel in connections[..^1])
        {
            Assert.Equal(new[] { LoopbackAgent.PolicyPath, Resume }, channel.Select(c => c.Path));
            Assert.All(channel, c => Assert.DoesNotContain(c.Headers.Keys, k => k.StartsWith("cercano-")));
        }
        Assert.Equal(new[] { LoopbackAgent.PolicyPath, LoopbackAgent.IdentityPath, LoopbackAgent.RetainedPath,
            LoopbackAgent.OwnerAttach }, connections.Last().Select(c => c.Path));
        var headers = calls.Last().Headers;
        Assert.Equal("chat", headers["cercano-conversation-id"].ToString());
        Assert.Equal("new", headers["cercano-ownership-epoch"].ToString());
        Assert.NotEqual(source.Terminals.Single(), headers["cercano-terminal-attachment"].ToString());
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("endpoint")]
    [InlineData("token")]
    public async Task DeclineCancelsAndChangedPublicationInvalidatesConsent(string change)
    {
        await Assert.ThrowsAsync<OperationCanceledException>(() => Open(_ => Task.FromResult(false)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open(_ =>
        {
            switch (change)
            {
                case "identity": target.Identity.Build = "changed"; break;
                case "endpoint": target.Endpoint = source.Address; break;
                case "token": target.TokenFile = Secret('c'); break;
            }
            File.WriteAllText(Publication, JsonSerializer.Serialize(target));
            return Task.FromResult(true);
        }));
        Assert.Equal(2, resumes.Count);
        Assert.All(resumes, r => Assert.False(r.ConfirmOriginalRecovery));
    }

    [Fact]
    public async Task IsolationBeforeBothControlsAndNoFallback()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open(_ =>
        {
            policy = false;
            return Task.FromResult(true);
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open());
        File.Delete(Publication);
        await Assert.ThrowsAsync<FileNotFoundException>(() => Open());
        Assert.Single(resumes);
        Assert.DoesNotContain(Resume, source.Calls);
    }

    [Fact]
    public async Task AmbiguousConfirmationNeverRetries()
    {
        unavailable = true;
        var error = await Assert.ThrowsAsync<RpcException>(() => Open(_ => Task.FromResult(true)));
        Assert.Equal(StatusCode.Unavailable, error.StatusCode);
        Assert.Equal(2, resumes.Count);
        Assert.DoesNotContain(calls, c => c.Path == LoopbackAgent.OwnerAttach);
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("takeover")]
    [InlineData("token")]
    [InlineData("source")]
    [InlineData("process")]
    [InlineData("unconfirmed")]
    [InlineData("challenge")]
    [InlineData("missing")]
    public async Task InvalidOfferNeverPrompts(string defect)
    {
        var offer = first.OriginalRecovery;
        switch (defect)
        {
            case "legacy": offer.Legacy = true; break;
            case "takeover": offer.Takeover = true; break;
            case "token": offer.Selection.TokenFile += "-other"; break;
            case "source": offer.Operation.Target.Host = "other"; break;
            case "process": offer.Operation.LegacyProcessIdentity = ""; break;
            case "unconfirmed": first.ConfirmationRequired = false; break;
            case "challenge": offer.Challenge = ""; break;
            case "missing": first.OriginalRecovery = null; break;
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open());
        Assert.Single(resumes);
    }

    [Theory]
    [InlineData("operation")]
    [InlineData("selection")]
    [InlineData("epoch")]
    [InlineData("owner")]
    [InlineData("again")]
    [InlineData("identity")]
    [InlineData("id")]
    public async Task InvalidRecoveryNeverAttaches(string defect)
    {
        switch (defect)
        {
            case "operation": second.OriginalRecovery.Operation.LegacyProcessIdentity = "other"; break;
            case "selection": second.OriginalRecovery.Selection.Endpoint += "0"; break;
            case "epoch": second.Owner.Epoch = "old-epoch"; break;
            case "owner": second.CurrentOwner = false; break;
            case "again": second.ConfirmationRequired = true; break;
            case "identity": second.Identity.Build = "different"; break;
            case "id": second.OperationId = "other"; break;
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open(_ => Task.FromResult(true)));
        Assert.Equal(2, resumes.Count);
        Assert.DoesNotContain(calls, c => c.Path == LoopbackAgent.OwnerAttach);
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("decline")]
    [InlineData("changed")]
    [InlineData("other")]
    [InlineData("republished")]
    public async Task TerminalConsentTargetsOnlyOneAttachment(string scenario)
    {
        first.OriginalRecovery = null;
        first.ConfirmationRequired = false;
        first.Owner = second.Owner;
        first.Ready = true;
        conflict = scenario;
        int prompts = 0;
        Task<AgentSession> Attempt() => session.ReopenAsync("chat", _ => throw new InvalidOperationException(), timeout.Token, id =>
        {
            Assert.Equal("chat", id);
            prompts++;
            if (scenario == "republished") File.Delete(Publication);
            return Task.FromResult(scenario != "decline");
        });
        if (scenario == "accept") { using var result = await Attempt(); Assert.Equal("chat", result.PinnedConversation); }
        else if (scenario == "decline") await Assert.ThrowsAnyAsync<OperationCanceledException>(Attempt);
        else if (scenario == "republished") await Assert.ThrowsAnyAsync<IOException>(Attempt);
        else Assert.Equal(StatusCode.AlreadyExists, (await Assert.ThrowsAsync<RpcException>(Attempt)).StatusCode);
        Assert.Equal(scenario == "other" ? 0 : 1, prompts);
        Assert.Single(resumes);
        var targeted = calls.Where(c => c.Headers.ContainsKey(Takeover)).ToArray();
        if (scenario is "accept" or "changed")
        {
            var call = Assert.Single(targeted);
            Assert.Equal(LoopbackAgent.OwnerAttach, call.Path);
            Assert.Equal("original", call.Headers[Takeover].ToString());
        }
        else Assert.Empty(targeted);
    }

    [Fact]
    public async Task ReplacedTerminalIsNotifiedWithoutLosingDraft()
    {
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, source.Address, timeout.Token);
        await model.HistoryLoaded;
        model.Draft = "unfinished";
        Assert.True(model.CanSend);
        source.Revoke.SetResult();
        for (var i = 0; i < 100 && !model.Status.Contains("control"); i++) await Task.Delay(10);
        Assert.Contains("control", model.Status);
        Assert.Equal("unfinished", model.Draft);
        Assert.False(model.CanSend);
    }
}
