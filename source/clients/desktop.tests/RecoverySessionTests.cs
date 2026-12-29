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
    private Wire.RetainedSessionState oldState = Wire.RetainedSessionState.Retained;
    private StatusCode discovery = StatusCode.OK, oldIdentity = StatusCode.OK;
    private string oldBuild = "a";
    private Action? probed, offered;
    private const string Lookup = "/agent.Agent/LookupConversationOwner";
    private Wire.LookupConversationOwnerResponse? lookup; // null: coordinator predates the lookup
    private StatusCode lookupStatus = StatusCode.Unimplemented;
    private int lookups;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
        destination = builder.Build();
        destination.Run(HandleAsync);
        await destination.StartAsync(timeout.Token);
        source = await LoopbackAgent.StartAsync(timeout.Token, true, viewer: new(new()
            { HostInstance = requester.Host, Build = requester.Build, Contract = requester.Contract, SchemaVersion = requester.Schema })
            { Fresh = new("own-epoch") });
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
        response.ContentType = "application/grpc";
        calls.Enqueue((request.Path.Value!, context.Connection.Id, new HeaderDictionary(request.Headers.ToDictionary())));
        if (request.Path.Value == Lookup && lookup == null)
        {
            Interlocked.Increment(ref lookups);
            response.Headers["grpc-status"] = ((int)lookupStatus).ToString();
            return;
        }
        IMessage reply;
        var old = request.Headers["x-cercano-development-host"] == "old";
        switch (request.Path.Value)
        {
            case LoopbackAgent.PolicyPath:
                reply = new Wire.GetCredentialPolicyResponse { CredentialsDisabled = policy };
                break;
            case Lookup:
                Interlocked.Increment(ref lookups);
                var asked = Wire.LookupConversationOwnerRequest.Parser.ParseFrom(body.ToArray()[5..]);
                Assert.Equal(new() { Target = target.Identity, ConversationId = "chat" }, asked);
                reply = lookup!;
                break;
            case Resume:
                var control = Wire.LifecycleControlRequest.Parser.ParseFrom(body.ToArray()[5..]);
                resumes.Enqueue(control);
                if (unavailable && control.ConfirmOriginalRecovery)
                {
                    response.Headers["grpc-status"] = "14";
                    return;
                }
                if (discovery != StatusCode.OK)
                {
                    response.Headers["grpc-status"] = ((int)discovery).ToString();
                    return;
                }
                if (!control.ConfirmOriginalRecovery) offered?.Invoke(); // before this reply is serialized
                reply = control.ConfirmOriginalRecovery ? second : first;
                break;
            case LoopbackAgent.IdentityPath:
                if (old && oldIdentity != StatusCode.OK)
                {
                    response.Headers["grpc-status"] = ((int)oldIdentity).ToString();
                    return;
                }
                reply = new Wire.GetDevelopmentHostIdentityResponse { HostInstance = old ? "old" : "latest",
                    Build = old ? oldBuild : "b", Contract = "contract", SchemaVersion = 1 };
                break;
            case LoopbackAgent.RetainedPath:
                reply = new Wire.CheckRetainedSessionResponse { State = old ? oldState : Wire.RetainedSessionState.Retained };
                if (old) probed?.Invoke();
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
            Owner = new() { Conversation = "chat" } };
        Assert.Equal(expected, resumes.First());
        Assert.Equal(prompts + 1, resumes.Count);
        if (recovery)
        {
            expected.RecoveryChallenge = "nonce";
            expected.ConfirmOriginalRecovery = true;
            Assert.Equal(expected, resumes.Last());
        }
        var connections = calls.GroupBy(c => c.Connection).ToArray();
        Assert.Equal(prompts + 3, connections.Length);
        Assert.All(calls, c =>
        {
            Assert.Equal("latest", c.Headers["x-cercano-development-host"].ToString());
            Assert.Equal(new string('b', 64), c.Headers["x-cercano-development-token"].ToString());
        });
        foreach (var (index, channel) in connections[..^1].Index())
        {
            Assert.Equal(new[] { LoopbackAgent.PolicyPath, index == 0 ? Lookup : Resume }, channel.Select(c => c.Path));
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
        if (scenario == "accept") { using var result = await Attempt(); Assert.Equal("chat", result.PinnedConversation); Assert.True(result.ReconnectedToLiveOwner); }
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

    private void PublishOwner(string? address = null)
    {
        var hosts = Path.Combine(root, "hosts");
        Directory.CreateDirectory(hosts);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hosts, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var record = Path.Combine(hosts, "old.json");
        File.WriteAllText(record, JsonSerializer.Serialize(new { Identity = first.OriginalRecovery.Operation.Source,
            Endpoint = address ?? target.Endpoint, TokenFile = Secret('d') }));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(record, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    // An endpoint lets the coordinator transfer the chat, which cancels its running work.
    private void AssertNothingStopped() => Assert.All(resumes, r =>
    {
        Assert.Equal("", r.DestinationEndpoint);
        Assert.False(r.ConfirmOriginalRecovery);
    });

    [Fact]
    public async Task ReconnectsToVerifiedLiveOwnerBeforeRecovery()
    {
        PublishOwner();
        using var reopened = await Open();
        Assert.Equal("chat", reopened.PinnedConversation);
        Assert.Single(resumes);
        AssertNothingStopped();
        var attached = Assert.Single(calls, c => c.Path == LoopbackAgent.OwnerAttach).Headers;
        Assert.Equal("old", attached["cercano-host-instance"].ToString());
        Assert.Equal("old-epoch", attached["cercano-ownership-epoch"].ToString());
        Assert.Equal(new string('d', 64), attached["x-cercano-development-token"].ToString());
        Assert.False(attached.ContainsKey(Takeover));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LiveOwnerStillRequiresTerminalConsent(bool accept)
    {
        PublishOwner();
        conflict = "accept";
        var prompts = 0;
        Task<AgentSession> Attempt() => session.ReopenAsync("chat", _ => throw new Xunit.Sdk.XunitException("Termination offered"),
            timeout.Token, _ => { prompts++; return Task.FromResult(accept); });
        if (accept) { using var reopened = await Attempt(); Assert.Equal("chat", reopened.PinnedConversation); }
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(Attempt);
        Assert.Equal(1, prompts);
        AssertNothingStopped();
        var targeted = calls.Where(c => c.Headers.ContainsKey(Takeover)).ToArray();
        if (accept) Assert.Equal("old", Assert.Single(targeted).Headers["cercano-host-instance"].ToString());
        else Assert.Empty(targeted);
    }

    [Theory]
    [InlineData("retired")]
    [InlineData("stale")]
    [InlineData("unreachable")]
    [InlineData("missing")]
    public async Task UnavailableLiveOwnerFallsBackToWarning(string reason)
    {
        if (reason != "missing") PublishOwner();
        if (reason == "retired") oldState = Wire.RetainedSessionState.Retired;
        if (reason == "stale") oldState = Wire.RetainedSessionState.Stale;
        if (reason == "unreachable") oldIdentity = StatusCode.Unavailable;
        var prompts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Open(_ => { prompts++; return Task.FromResult(false); }));
        Assert.Equal(1, prompts);
        AssertNothingStopped();
        Assert.DoesNotContain(calls, c => c.Path == LoopbackAgent.OwnerAttach);
    }

    [Theory]
    [InlineData("build")]
    [InlineData("denied")]
    [InlineData("record")]
    [InlineData("permissions")]
    [InlineData("ambiguous")]
    public async Task UnverifiedLiveOwnerNeverAttachesOrPrompts(string defect)
    {
        PublishOwner();
        var record = Path.Combine(root, "hosts", "old.json");
        switch (defect)
        {
            case "build": oldBuild = "different"; break;
            case "denied": oldIdentity = StatusCode.PermissionDenied; break;
            case "record": File.WriteAllText(record, File.ReadAllText(record).Replace("\"Build\":\"a\"", "\"Build\":\"x\"")); break;
            case "permissions":
                if (OperatingSystem.IsWindows()) return;
                File.SetUnixFileMode(record, UnixFileMode.UserRead | UnixFileMode.OtherRead);
                break;
            case "ambiguous": File.Copy(record, Path.Combine(root, "hosts", "copy.json")); break;
        }
        await Assert.ThrowsAnyAsync<Exception>(() => Open(_ => throw new Xunit.Sdk.XunitException("Termination offered")));
        AssertNothingStopped();
        Assert.DoesNotContain(calls, c => c.Path == LoopbackAgent.OwnerAttach);
    }

    [Fact]
    public async Task WaitsForClosingOwnerInsteadOfOfferingTermination()
    {
        PublishOwner();
        oldState = Wire.RetainedSessionState.Closed;
        probed = () =>
        {
            first.OriginalRecovery = null;
            first.ConfirmationRequired = false;
            first.Owner = second.Owner;
            first.Ready = true;
        };
        using var reopened = await Open();
        Assert.Equal(2, resumes.Count);
        AssertNothingStopped();
        Assert.Equal("latest", calls.Last(c => c.Path == LoopbackAgent.OwnerAttach).Headers["cercano-host-instance"].ToString());
    }

    // Restart: the old owner is shutting down, so it is unreachable while the coordinator
    // still offers recovery; once it exits the next ordinary resume succeeds by itself.
    private void ReadyAfterOffers(int offers)
    {
        var served = 0;
        offered = () =>
        {
            if (++served <= offers) return;
            first.OriginalRecovery = null;
            first.ConfirmationRequired = false;
            first.Owner = second.Owner;
            first.Ready = true;
        };
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task TransientShutdownRechecksBeforeWarning(int offers)
    {
        PublishOwner();
        oldIdentity = StatusCode.Unavailable;
        ReadyAfterOffers(offers);
        using var reopened = await Open();
        Assert.Equal(target.Endpoint, reopened.Address);
        Assert.Equal("chat", reopened.PinnedConversation);
        Assert.Equal(offers + 1, resumes.Count);
        AssertNothingStopped();
        Assert.Equal("latest", calls.Last(c => c.Path == LoopbackAgent.OwnerAttach).Headers["cercano-host-instance"].ToString());
    }

    [Fact]
    public async Task PersistentUnreachableOwnerStillWarnsWithinBudget()
    {
        PublishOwner();
        oldIdentity = StatusCode.Unavailable;
        var prompts = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Open(_ => { prompts++; return Task.FromResult(false); }));
        Assert.Equal(1, prompts);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString());
        Assert.True(resumes.Count > 1);
        AssertNothingStopped();
        Assert.DoesNotContain(calls, c => c.Path == LoopbackAgent.OwnerAttach);
    }

    [Fact]
    public async Task CancellingDuringRecheckNeverPromptsOrConfirms()
    {
        PublishOwner();
        oldIdentity = StatusCode.Unavailable;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        offered = () => cancel.CancelAfter(100); // lands in the recheck wait, after the offer arrives
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.ReopenAsync("chat", _ => throw new Xunit.Sdk.XunitException("Termination offered"), cancel.Token));
        AssertNothingStopped();
        Assert.DoesNotContain(calls, c => c.Path == LoopbackAgent.OwnerAttach);
    }

    [Fact]
    public async Task ReconnectsWhenOwnHostHoldsTheChat()
    {
        // The coordinator makes no offer when the requester already hosts the chat.
        discovery = StatusCode.FailedPrecondition;
        using var reopened = await Open();
        Assert.Equal(source.Address, reopened.Address);
        Assert.Equal("chat", reopened.PinnedConversation);
        var acquired = Assert.Single(source.AcquireCalls).Request;
        Assert.Equal(requester, acquired.Target);
        Assert.Equal(new Wire.LifecycleOwner { Conversation = "chat" }, acquired.Owner);
        AssertNothingStopped();
    }

    private void LookupFinds(Wire.LifecycleIdentity owner, string epoch) => lookup = new()
    {
        Identity = target.Identity.Clone(), State = Wire.ConversationOwnerState.Owned, OwnerIdentity = owner.Clone(),
        Owner = new() { Conversation = "chat", Host = owner.Host, Epoch = epoch }
    };

    [Fact]
    public async Task LookupReconnectsWhereTheHostCannotBeStopped()
    {
        PublishOwner();
        LookupFinds(first.OriginalRecovery.Operation.Source, "old-epoch");
        discovery = StatusCode.Unknown; // containment refuses, as for Homebrew or outside macOS
        using var reopened = await Open();
        Assert.True(reopened.ReconnectedToLiveOwner);
        Assert.Empty(resumes);
        var attached = Assert.Single(calls, c => c.Path == LoopbackAgent.OwnerAttach).Headers;
        Assert.Equal("old", attached["cercano-host-instance"].ToString());
        Assert.Equal("old-epoch", attached["cercano-ownership-epoch"].ToString());
        Assert.False(attached.ContainsKey(Takeover));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LookupStillRequiresTerminalConsent(bool accept)
    {
        PublishOwner();
        LookupFinds(first.OriginalRecovery.Operation.Source, "old-epoch");
        conflict = "accept";
        var prompts = 0;
        Task<AgentSession> Attempt() => session.ReopenAsync("chat", _ => throw new Xunit.Sdk.XunitException("Termination offered"),
            timeout.Token, _ => { prompts++; return Task.FromResult(accept); });
        if (accept) { using var reopened = await Attempt(); Assert.True(reopened.ReconnectedToLiveOwner); }
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(Attempt);
        Assert.Equal(1, prompts);
        Assert.Empty(resumes);
        Assert.Equal(accept ? 1 : 0, calls.Count(c => c.Headers.ContainsKey(Takeover)));
    }

    [Theory]
    [InlineData("answering")]
    [InlineData("state")]
    [InlineData("conversation")]
    [InlineData("epoch")]
    [InlineData("host")]
    [InlineData("record")]
    [InlineData("build")]
    [InlineData("own")]
    [InlineData("unowned")]
    [InlineData("refused")]
    public async Task LookupMismatchFailsClosed(string defect)
    {
        PublishOwner();
        LookupFinds(first.OriginalRecovery.Operation.Source, "old-epoch");
        switch (defect)
        {
            case "answering": lookup!.Identity.Build = "other"; break;
            case "state": lookup!.State = Wire.ConversationOwnerState.Unspecified; break;
            case "conversation": lookup!.Owner.Conversation = "other"; break;
            case "epoch": lookup!.Owner.Epoch = ""; break;
            case "host": lookup!.OwnerIdentity.Host = "other"; break;
            case "record": lookup!.OwnerIdentity.Build = "other"; break;
            case "build": oldBuild = "other"; break;
            case "own": LookupFinds(requester, "own-epoch"); lookup!.OwnerIdentity.Build = "other"; break;
            case "unowned": lookup!.State = Wire.ConversationOwnerState.Unowned; break;
            case "refused": lookup = null; lookupStatus = StatusCode.PermissionDenied; break;
        }
        await Assert.ThrowsAnyAsync<Exception>(() => Open());
        Assert.Equal(1, lookups);
        Assert.Empty(resumes);
        Assert.DoesNotContain(calls, c => c.Path == LoopbackAgent.OwnerAttach);
        Assert.Empty(source.AcquireCalls);
    }

    [Theory]
    [InlineData("unowned")]
    [InlineData("reserved")]
    [InlineData("destination")]
    public async Task LookupKeepsOrdinaryResume(string state)
    {
        first.OriginalRecovery = null;
        first.ConfirmationRequired = false;
        first.Owner = second.Owner;
        first.Ready = true;
        LookupFinds(target.Identity, "new");
        if (state != "destination") lookup!.OwnerIdentity = null;
        if (state == "unowned") { lookup!.State = Wire.ConversationOwnerState.Unowned; lookup.Owner = null; }
        if (state == "reserved")
        {
            lookup!.State = Wire.ConversationOwnerState.Reserved;
            lookup.Owner = new() { Conversation = "chat", Host = "old", Epoch = "old-epoch" };
        }
        using var reopened = await Open();
        Assert.Equal(target.Endpoint, reopened.Address);
        Assert.Equal(state == "destination", reopened.ReconnectedToLiveOwner);
        Assert.Single(resumes);
        AssertNothingStopped();
    }

    [Theory]
    [InlineData("unreachable")]
    [InlineData("missing")]
    public async Task LookupUnavailableOwnerStillWarnsBeforeTermination(string reason)
    {
        if (reason != "missing") PublishOwner();
        LookupFinds(first.OriginalRecovery.Operation.Source, "old-epoch");
        oldIdentity = StatusCode.Unavailable;
        var prompts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Open(_ => { prompts++; return Task.FromResult(false); }));
        Assert.Equal(1, prompts);
        AssertNothingStopped();
        // An unreachable owner may be exiting on restart, so it is rechecked within the bounded wait.
        var probes = calls.Count(c => c.Path == LoopbackAgent.IdentityPath);
        if (reason == "missing") Assert.Equal(0, probes);
        else Assert.True(probes > 1, probes.ToString());
    }

    [Fact]
    public async Task LookupReconnectsToOwnHost()
    {
        LookupFinds(requester, "own-epoch");
        using var reopened = await Open();
        Assert.Equal(source.Address, reopened.Address);
        // Attached without a takeover: no other client, so no reply is running there.
        Assert.False(reopened.ReconnectedToLiveOwner);
        Assert.Empty(resumes);
        Assert.Empty(source.AcquireCalls);
    }

    [Fact]
    public async Task SendToLiveOwnerReconnectsAndKeepsDraftUnsent()
    {
        Wire.Conversation[] chats = [new() { Id = "existing", Title = "Existing" }, new() { Id = "chat", Title = "Chat" }];
        await using var home = await LoopbackAgent.StartAsync(timeout.Token, true, viewer: new(new()
            { HostInstance = requester.Host, Contract = requester.Contract, SchemaVersion = requester.Schema }), conversations: chats);
        await using var live = await LoopbackAgent.StartAsync(timeout.Token, true, viewer: new(new()
            { HostInstance = "old", Build = "a", Contract = "contract", SchemaVersion = 1 }), conversations: chats,
            inputs: new() { Turn = (response, _, ct) => LoopbackAgent.WriteMessageAsync(response,
                new Wire.StreamProcessResponse { FinalResponse = new() { Output = "Done" } }, ct) });
        PublishOwner(live.Address);
        var selection = Path.Combine(root, "home.json");
        File.WriteAllText(selection, JsonSerializer.Serialize(new { Identity = requester, Endpoint = home.Address,
            TokenFile = Path.Combine(root, "a"), Conversation = "existing", Epoch = "current" }));
        var owner = await AgentSession.AttachPinnedAsync(selection, timeout.Token);
        var model = new WorkspaceViewModel
        {
            ResumeOwner = async (id, ct) => await owner.ReopenAsync(id, _ => throw new Xunit.Sdk.XunitException("Termination offered"), ct),
            AdoptChat = replacement => owner = (AgentSession)replacement
        };
        try
        {
            await model.LoadAsync(owner, home.Address, timeout.Token);
            await model.HistoryLoaded.WaitAsync(timeout.Token);
            model.Selected = model.Chats.Single(c => c.Id == "chat");
            await model.HistoryLoaded.WaitAsync(timeout.Token);
            model.Draft = "follow up";
            Assert.True(model.CanSubmit);
            await model.Submit();
            Assert.Equal(live.Address, owner.Address);
            Assert.Empty(live.OwnerSendRequests);
            Assert.Equal("follow up", model.Draft);
            Assert.Contains("Not sent", model.Status);
            Assert.True(model.CanSend);
            await model.Submit();
            Assert.Equal("follow up", Assert.Single(live.OwnerSendRequests).Input);
            AssertNothingStopped();
        }
        finally
        {
            model.DisposeRetainedSessions();
            owner.Dispose();
        }
    }

    [Fact]
    public async Task SendToIdleOwnHostChatSendsOnce()
    {
        // This client's own host already has the chat and no other client is attached,
        // so no reply can be running there: one Send resumes and sends.
        Wire.Conversation[] chats = [new() { Id = "existing", Title = "Existing" }, new() { Id = "chat", Title = "Chat" }];
        await using var home = await LoopbackAgent.StartAsync(timeout.Token, true, viewer: new(new()
            { HostInstance = requester.Host, Build = requester.Build, Contract = requester.Contract, SchemaVersion = requester.Schema }),
            conversations: chats, inputs: new() { Turn = (response, _, ct) => LoopbackAgent.WriteMessageAsync(response,
                new Wire.StreamProcessResponse { FinalResponse = new() { Output = "Done" } }, ct) });
        LookupFinds(requester, "own-epoch");
        var selection = Path.Combine(root, "home.json");
        File.WriteAllText(selection, JsonSerializer.Serialize(new { Identity = requester, Endpoint = home.Address,
            TokenFile = Path.Combine(root, "a"), Conversation = "existing", Epoch = "current" }));
        var owner = await AgentSession.AttachPinnedAsync(selection, timeout.Token);
        var model = new WorkspaceViewModel
        {
            ResumeOwner = async (id, ct) => await owner.ReopenAsync(id, _ => throw new Xunit.Sdk.XunitException("Termination offered"), ct),
            AdoptChat = replacement => owner = (AgentSession)replacement
        };
        try
        {
            await model.LoadAsync(owner, home.Address, timeout.Token);
            await model.HistoryLoaded.WaitAsync(timeout.Token);
            model.Selected = model.Chats.Single(c => c.Id == "chat");
            await model.HistoryLoaded.WaitAsync(timeout.Token);
            model.Draft = "follow up";
            await model.Submit();
            Assert.Equal("chat", owner.PinnedConversation);
            Assert.Equal("follow up", Assert.Single(home.OwnerSendRequests).Input);
            Assert.DoesNotContain("Not sent", model.Status);
            Assert.Empty(resumes);
            Assert.Empty(home.AcquireCalls);
            AssertNothingStopped();
        }
        finally
        {
            model.DisposeRetainedSessions();
            owner.Dispose();
        }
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
