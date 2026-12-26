using System.Text;
using System.Text.Json;
using Grpc.Core;
using Xunit;
using Xunit.Abstractions;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class ViewerResumeTests(ITestOutputHelper output)
{
    private const string Lifetime = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string DevelopmentToken = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Conversation = "viewer-chat";
    private const string OwnershipEpoch = "fixture-ownership";
    private const string TurnEpoch = "fixture-turn";
    private const ulong Generation = 3;
    private const ulong FirstSequence = 7;
    private const string FirstText = "blue";
    private const string SecondText = " maple";

    private sealed class UnixPinTheoryAttribute : TheoryAttribute
    {
        public UnixPinTheoryAttribute()
        {
            if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
                Skip = "Pinned sessions require private Unix token files on macOS or Linux.";
        }
    }

    [UnixPinTheory]
    [InlineData(Lifetime, Lifetime)]
    [InlineData(Lifetime, "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    [InlineData(Lifetime, null)]
    [InlineData(null, Lifetime)]
    public async Task ResumesOnlyWithMatchingViewerLifetime(string? initialLifetime, string? retryLifetime)
    {
        const string disableCredentials = "CERCANO_DISABLE_CREDENTIALS";
        var previous = Environment.GetEnvironmentVariable(disableCredentials);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("viewer-resume-");
        try
        {
            Environment.SetEnvironmentVariable(disableCredentials, "1");
            var identity = new Wire.GetDevelopmentHostIdentityResponse
            {
                HostInstance = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", SchemaVersion = 1
            };
            var script = new LoopbackAgent.ViewerScript(identity,
                new(initialLifetime, StatusCode.Unavailable, Delta(FirstSequence, FirstText)),
                new(retryLifetime, StatusCode.OK, Delta(FirstSequence + 2, SecondText), new Wire.StreamProcessResponse
                {
                    TurnEpoch = TurnEpoch, TurnGeneration = Generation, EventSequence = FirstSequence + 3,
                    FinalResponse = new() { Output = FirstText + SecondText }
                }));
            await using var agent = await LoopbackAgent.StartAsync(token, credentialsDisabled: true, viewer: script);
            var tokenFile = Path.Combine(root.FullName, "development-token");
            var pinFile = Path.Combine(root.FullName, "selection.json");
            await WritePrivateFileAsync(tokenFile, DevelopmentToken, token);
            await WritePrivateFileAsync(pinFile, JsonSerializer.Serialize(new
            {
                Endpoint = agent.Address, TokenFile = tokenFile, Conversation, Epoch = OwnershipEpoch,
                Identity = new
                {
                    Host = identity.HostInstance, identity.Build, identity.Contract,
                    Schema = identity.SchemaVersion, Store = "fixture-store"
                }
            }), token);

            using var session = await AgentSession.AttachPinnedAsync(pinFile, token, observe: true);
            var vm = new WorkspaceViewModel();
            await vm.WatchAsync(session, token);

            Assert.False(timeout.IsCancellationRequested);
            var shouldRetry = initialLifetime != null;
            var shouldResume = shouldRetry && retryLifetime == initialLifetime;
            Assert.Equal(1, vm.Transcript.Count);
            var row = vm.Transcript[0];
            Assert.Equal(shouldResume ? FirstText + SecondText : FirstText, row.Text);
            Assert.False(row.IsStreaming);
            Assert.Equal(shouldResume ? "Read only · live viewing ended" : "Read only · lost access to terminal replies",
                vm.Status);

            string[] attempt = [LoopbackAgent.PolicyPath, LoopbackAgent.IdentityPath, LoopbackAgent.RetainedPath, LoopbackAgent.ObservePath];
            Assert.Equal(shouldRetry ? [.. attempt, .. attempt] : attempt, agent.Calls.ToArray());
            var calls = agent.ViewerCalls.ToArray();
            Assert.All(calls, call => Assert.Equal(DevelopmentToken, call.Token));
            var firstConnection = Assert.Single(calls[..attempt.Length].Select(call => call.ConnectionId).Distinct());
            if (shouldRetry)
            {
                var secondConnection = Assert.Single(calls[attempt.Length..].Select(call => call.ConnectionId).Distinct());
                Assert.NotEqual(firstConnection, secondConnection);
            }

            Assert.Equal(shouldRetry ? 2 : 1, agent.RetainedRequests.Count);
            Assert.All(agent.RetainedRequests, request => Assert.Equal(new Wire.CheckRetainedSessionRequest
            {
                HostInstance = identity.HostInstance, ConversationId = Conversation, OwnershipEpoch = OwnershipEpoch
            }, request));

            var observed = agent.ObserveRequests.ToArray();
            Assert.Equal(shouldRetry ? 2 : 1, observed.Length);
            Assert.Null(observed[0].Lifetime);
            Assert.Equal(new Wire.AttachConversationRequest { ConversationId = Conversation }, observed[0].Request);
            if (shouldRetry)
            {
                Assert.Equal(Lifetime, observed[1].Lifetime);
                Assert.Equal(new Wire.AttachConversationRequest
                {
                    ConversationId = Conversation, AfterTurnEpoch = TurnEpoch,
                    AfterTurnGeneration = Generation, AfterEventSequence = FirstSequence
                }, observed[1].Request);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(disableCredentials, previous);
            root.Delete(recursive: true);
        }
    }

    [UnixPinTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedOwnerNeverRepeatsSend(bool interrupt)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("owner-resume-");
        try
        {
            var identity = new Wire.GetDevelopmentHostIdentityResponse
            {
                HostInstance = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", SchemaVersion = 1
            };
            var script = new LoopbackAgent.ViewerScript(identity);
            await using var agent = await LoopbackAgent.StartAsync(token, credentialsDisabled: true, viewer: script);
            var tokenFile = Path.Combine(root.FullName, "development-token");
            var pinFile = Path.Combine(root.FullName, "selection.json");
            await WritePrivateFileAsync(tokenFile, DevelopmentToken, token);
            await WritePrivateFileAsync(pinFile, JsonSerializer.Serialize(new
            {
                Endpoint = agent.Address, TokenFile = tokenFile, Conversation, Epoch = OwnershipEpoch,
                Identity = new
                {
                    Host = identity.HostInstance, identity.Build, identity.Contract,
                    Schema = identity.SchemaVersion, Store = "fixture-store"
                }
            }), token);

            using var session = interrupt
                ? await AgentSession.AttachPinnedAsync(pinFile, token)
                : await LocalAgent.ConnectOutputAsync(JsonSerializer.Serialize(new { session = pinFile }), token);
            File.Delete(pinFile); // recovery must use the original validated selection
            if (interrupt)
            {
                var chunks = new List<string>();
                var error = await Assert.ThrowsAsync<RpcException>(async () =>
                {
                    await foreach (var item in session.SendAsync(Conversation, "only once", token))
                        chunks.Add(item.TokenDelta.Content);
                });
                Assert.Equal(StatusCode.Unavailable, error.StatusCode);
                Assert.Equal(["partial"], chunks);
            }
            Assert.Single(await session.ListAsync(token));
            string[] check = [LoopbackAgent.PolicyPath, LoopbackAgent.IdentityPath, LoopbackAgent.RetainedPath, LoopbackAgent.OwnerAttach];
            string[] expected = interrupt ? [..check, LoopbackAgent.OwnerSend, ..check, LoopbackAgent.ListPath] : [..check, LoopbackAgent.ListPath];
            Assert.Equal(expected, agent.Calls.ToArray());
            Assert.NotEmpty(Assert.Single(agent.Terminals.Distinct()));
            Assert.Equal(interrupt ? 2 : 1, agent.ViewerCalls.Select(c => c.ConnectionId).Distinct().Count());
            Assert.All(agent.ViewerCalls, call => Assert.Equal(DevelopmentToken, call.Token));
            if (interrupt)
            {
                var request = Assert.Single(agent.OwnerSendRequests);
                var expectedWorkDir = Environment.CurrentDirectory;
                output.WriteLine($"WorkDir = \"{request.WorkDir}\"; expected = \"{expectedWorkDir}\"; DebugMode = {request.DebugMode}");
                Assert.Multiple(
                    () => Assert.Equal(expectedWorkDir, request.WorkDir),
                    () => Assert.False(request.DebugMode));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [UnixPinTheory]
    [InlineData("success")]
    [InlineData("unavailable")]
    [InlineData("wrong identity")]
    [InlineData("stale owner")]
    public async Task FreshAcquisitionLeavesOriginalOwnerAttached(string scenario)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("owner-fresh-");
        try
        {
            const string freshEpoch = "fresh-epoch";
            var identity = new Wire.LifecycleIdentity
            {
                Host = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", Schema = 1, Store = "fixture-store"
            };
            var script = new LoopbackAgent.ViewerScript(new()
            {
                HostInstance = identity.Host, Build = identity.Build, Contract = identity.Contract, SchemaVersion = identity.Schema
            })
            {
                Fresh = new(freshEpoch, scenario == "unavailable" ? StatusCode.Unavailable : StatusCode.OK,
                    WrongIdentity: scenario == "wrong identity", Stale: scenario == "stale owner")
            };
            await using var agent = await LoopbackAgent.StartAsync(token, credentialsDisabled: true, viewer: script);
            var tokenFile = Path.Combine(root.FullName, "development-token");
            var pinFile = Path.Combine(root.FullName, "selection.json");
            await WritePrivateFileAsync(tokenFile, DevelopmentToken, token);
            await WritePrivateFileAsync(pinFile, JsonSerializer.Serialize(new
            {
                Endpoint = agent.Address, TokenFile = tokenFile, Conversation, Epoch = OwnershipEpoch, Identity = identity
            }), token);

            using (var viewer = await AgentSession.AttachPinnedAsync(pinFile, token, observe: true))
                await Assert.ThrowsAsync<InvalidOperationException>(() => viewer.AcquireFreshAsync(token));
            using (var unpinned = await AgentSession.AttachAsync(agent.Address, token))
                await Assert.ThrowsAsync<InvalidOperationException>(() => unpinned.AcquireFreshAsync(token));
            Assert.Empty(agent.AcquireCalls);
            agent.Calls.Clear();
            agent.ViewerCalls.Clear();
            agent.RetainedRequests.Clear();

            using var session = await AgentSession.AttachPinnedAsync(pinFile, token);
            var originalObserver = session.Observer;
            Assert.NotNull(originalObserver);
            File.Delete(pinFile);
            File.Delete(tokenFile);
            using var isolationSettingChanged = new AgentSessionTests.CredentialEnvironment("0");
            if (scenario == "success")
            {
                using var fresh = await session.AcquireFreshAsync(token);
                Assert.True(fresh.IsPinned);
                Assert.Equal(session.Address, fresh.Address);
                Assert.Equal(session.NavigationIdentity, fresh.NavigationIdentity);
                Assert.NotNull(fresh.Observer);
                Assert.NotSame(originalObserver, fresh.Observer);
                Assert.Equal(Assert.Single(agent.AcquireCalls).Request.Owner.Conversation, fresh.PinnedConversation);
                await Assert.ThrowsAsync<InvalidOperationException>(() => fresh.SetCloudProfileKeyAsync("fixture", "dummy", token));
                await fresh.ReleaseAsync(token);
            }
            else if (scenario == "unavailable")
            {
                var error = await Assert.ThrowsAsync<RpcException>(() => session.AcquireFreshAsync(token));
                Assert.Equal(StatusCode.Unavailable, error.StatusCode);
            }
            else
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => session.AcquireFreshAsync(token));
            }

            Assert.Equal(Conversation, session.PinnedConversation);
            Assert.Same(originalObserver, session.Observer);
            Assert.Single(await session.ListAsync(token));
            var acquisition = Assert.Single(agent.AcquireCalls);
            var freshConversation = acquisition.Request.Owner.Conversation;
            Assert.True(Guid.TryParse(freshConversation, out var id));
            Assert.NotEqual(Guid.Empty, id);
            Assert.NotEqual(Conversation, freshConversation);
            Assert.Equal(new Wire.LifecycleControlRequest { Target = identity, Owner = new() { Conversation = freshConversation } },
                acquisition.Request);
            Assert.Equal(2, acquisition.Headers.Count);
            Assert.Equal(identity.Host, acquisition.Headers["x-cercano-development-host"]);
            Assert.Equal(DevelopmentToken, acquisition.Headers["x-cercano-development-token"]);

            string[] originalAttach = [LoopbackAgent.PolicyPath, LoopbackAgent.IdentityPath, LoopbackAgent.RetainedPath, LoopbackAgent.OwnerAttach];
            string[] freshCalls = scenario switch
            {
                "success" => [.. originalAttach, LoopbackAgent.ReleasePath],
                "stale owner" => [.. originalAttach[..3]],
                _ => []
            };
            Assert.Equal([.. originalAttach, LoopbackAgent.AcquirePath, .. freshCalls, LoopbackAgent.ListPath], agent.Calls.ToArray());
            var calls = agent.ViewerCalls.ToArray();
            Assert.All(calls, call => Assert.Equal(DevelopmentToken, call.Token));
            var onOriginal = Assert.Single(calls[..(originalAttach.Length + 1)].Select(c => c.ConnectionId).Distinct());
            Assert.Equal(onOriginal, calls[^1].ConnectionId);
            if (freshCalls.Length > 0)
            {
                var onFresh = Assert.Single(calls[(originalAttach.Length + 1)..^1].Select(c => c.ConnectionId).Distinct());
                Assert.NotEqual(onOriginal, onFresh);
                Assert.Equal(new Wire.CheckRetainedSessionRequest
                {
                    HostInstance = identity.Host, ConversationId = freshConversation, OwnershipEpoch = freshEpoch
                }, agent.RetainedRequests.Last());
            }
            if (scenario == "success")
            {
                var release = Assert.Single(agent.ReleaseCalls);
                Assert.Equal(new Wire.LifecycleControlRequest
                {
                    Target = identity, Source = identity,
                    Owner = new() { Host = identity.Host, Conversation = freshConversation, Epoch = freshEpoch }
                }, release.Request);
                Assert.Equal(freshConversation, release.Headers["cercano-conversation-id"]);
                Assert.Equal(freshEpoch, release.Headers["cercano-ownership-epoch"]);
                var terminals = agent.Terminals.ToArray();
                Assert.Equal(2, terminals.Length);
                Assert.All(terminals, terminal => Assert.NotEmpty(terminal));
                Assert.NotEqual(terminals[0], terminals[1]);
                Assert.Equal(terminals[1], release.Headers["cercano-terminal-attachment"]);
            }
            else
            {
                Assert.Empty(agent.ReleaseCalls);
                Assert.Single(agent.Terminals);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task InstalledSelectionRejectsFixtureAndRelativePath()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => LocalAgent.ConnectOutputAsync(
            JsonSerializer.Serialize(new { session = "relative.json" }), default));
        var file = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid() + ".json");
        try
        {
            await File.WriteAllTextAsync(file, "{\"Fixture\":true}");
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => LocalAgent.ConnectOutputAsync(
                JsonSerializer.Serialize(new { session = file }), default));
            Assert.Contains("fixture", error.Message);
        }
        finally { File.Delete(file); }
    }

    private static Wire.StreamProcessResponse Delta(ulong sequence, string text) => new()
    {
        TurnEpoch = TurnEpoch, TurnGeneration = Generation, EventSequence = sequence,
        TokenDelta = new() { Content = text }
    };

    private static async Task WritePrivateFileAsync(string path, string content, CancellationToken token)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var file = new FileStream(path, options);
        await file.WriteAsync(Encoding.UTF8.GetBytes(content), token);
    }

    [Fact]
    public async Task LatestUsesFreshOwnership()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("owner-fresh-");
        const string state = "CERCANO_DEVELOPMENT_STATE";
        var prior = Environment.GetEnvironmentVariable(state);
        try
        {
            const string freshEpoch = "fresh-epoch";
            var identity = new Wire.LifecycleIdentity
            {
                Host = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", Schema = 1, Store = "fixture-store"
            };
            var script = new LoopbackAgent.ViewerScript(new()
            {
                HostInstance = identity.Host, Build = identity.Build, Contract = identity.Contract, SchemaVersion = identity.Schema
            })
            {
                Fresh = new(freshEpoch, StatusCode.OK)
            };
            await using var agent = await LoopbackAgent.StartAsync(token, credentialsDisabled: true, viewer: script);
            var tokenFile = Path.Combine(root.FullName, "development-token");
            var pinFile = Path.Combine(root.FullName, "current-target.json");
            await WritePrivateFileAsync(tokenFile, DevelopmentToken, token);
            await WritePrivateFileAsync(pinFile, JsonSerializer.Serialize(new
            {
                Endpoint = agent.Address, TokenFile = tokenFile, LaunchOperation = "other-launch", OperationFile = "other.json", Identity = identity
            }), token);

            Environment.SetEnvironmentVariable(state, root.FullName);
            using var session = await AgentSession.AttachLatestAsync(token);
            var request = Assert.Single(agent.AcquireCalls).Request;
            Assert.Empty(request.LaunchOperation);
            Assert.Empty(request.LaunchAction);
            Assert.Equal(request.Owner.Conversation, session.PinnedConversation);
            Assert.Equal(LoopbackAgent.PolicyPath, agent.Calls.First());
        }
        finally
        {
            Environment.SetEnvironmentVariable(state, prior);
            root.Delete(true);
        }
    }
}
