using System.Text.Json;
using Grpc.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class PinnedRenameTransportTests
{
    private const string Active = "owner-a";
    private const string Target = "restored-b";
    private const string OriginalTitle = "Restored connectivity…";
    private const string NewTitle = "Connectivity follow-up";

    [Fact]
    public Task CrossChatRenameUsesTargetBindingWithoutChangingActiveChat() =>
        ExerciseAsync(StatusCode.OK, false, false, StatusCode.OK);

    [Theory]
    [InlineData(StatusCode.PermissionDenied, false, false, null)]
    [InlineData(StatusCode.OK, false, true, null)]
    [InlineData(StatusCode.OK, true, false, StatusCode.AlreadyExists)]
    public Task CrossChatRenameFailsClosed(StatusCode acquireStatus, bool attached, bool wrongOwner, StatusCode? renameStatus) =>
        ExerciseAsync(acquireStatus, attached, wrongOwner, renameStatus);

    [Theory]
    [InlineData(StatusCode.OK, false, false, StatusCode.OK)]
    [InlineData(StatusCode.PermissionDenied, false, false, null)]
    [InlineData(StatusCode.OK, false, true, null)]
    [InlineData(StatusCode.OK, true, false, StatusCode.AlreadyExists)]
    public Task CrossChatArchiveUsesAuthorizedTargetOrFailsClosed(StatusCode acquireStatus, bool attached,
        bool wrongOwner, StatusCode? status) => ExerciseAsync(acquireStatus, attached, wrongOwner, status, archive: true);

    private static async Task ExerciseAsync(StatusCode acquireStatus, bool attached, bool wrongOwner,
        StatusCode? mutationStatus, bool archive = false)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("pinned-mutation-fixture-").FullName;
        try
        {
            var identity = new Wire.LifecycleIdentity
            { Host = "fixture-host", Contract = "contract", Schema = 1, Build = "a", Store = Path.Combine(root, "store") };
            var active = new Wire.LifecycleOwner { Host = identity.Host, Conversation = Active, Epoch = "epoch-a" };
            var target = new Wire.LifecycleOwner { Host = identity.Host, Conversation = Target, Epoch = "epoch-b" };
            var secret = new string('a', 64);
            var chats = new Wire.Conversation[] { new() { Id = Active, Title = "Owner A" }, new() { Id = Target, Title = OriginalTitle } };
            await using var agent = await LoopbackAgent.StartAsync(token, true,
                viewer: new(new() { HostInstance = identity.Host, Contract = identity.Contract, SchemaVersion = identity.Schema }),
                conversations: chats, rename: new(identity, secret, active, target, acquireStatus, attached, wrongOwner));
            var tokenFile = Path.Combine(root, "token");
            File.WriteAllText(tokenFile, secret);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead);
            var selection = Path.Combine(root, "owner.json");
            File.WriteAllText(selection, JsonSerializer.Serialize(new { Identity = identity, Endpoint = agent.Address,
                TokenFile = tokenFile, Conversation = Active, Epoch = active.Epoch }));
            using var session = await AgentSession.AttachPinnedAsync(selection, token);
            var vm = new WorkspaceViewModel();
            await vm.LoadAsync(session, agent.Address, token);
            await vm.HistoryLoaded.WaitAsync(token);
            var selected = Assert.IsType<ChatSummary>(vm.Selected);
            Assert.Equal(Active, selected.Id);
            Assert.Equal(OriginalTitle, vm.Chats.Single(c => c.Id == Target).Title);
            var activeTerminal = Assert.Single(agent.Terminals);

            bool confirmed = archive
                ? await vm.SetChatArchivedAsync(vm.Chats.Single(c => c.Id == Target), true)
                : await session.RenameAsync(Target, "  " + NewTitle + "  ", token);
            Assert.Same(selected, vm.Selected);
            Assert.Equal(Active, ((ITurnSession)session).PinnedConversation);
            Assert.Equal(Active, Assert.Single(agent.AttachRequests).ConversationId);
            Assert.Empty(agent.ReleaseCalls);
            Assert.DoesNotContain("/agent.Agent/LifecycleResume", agent.Calls);
            var calls = archive
                ? agent.ArchiveCalls.Select(c => (c.Request.ConversationId, Value: c.Request.Archived.ToString(), c.Headers, c.Status))
                : agent.RenameCalls.Select(c => (c.Request.ConversationId, Value: c.Request.Title, c.Headers, c.Status));
            if (mutationStatus is { } expected)
            {
                var call = Assert.Single(calls);
                Assert.Equal((Target, archive ? bool.TrueString : NewTitle), (call.ConversationId, call.Value));
                Assert.Equal((Target, target.Epoch, expected), (call.Headers["cercano-conversation-id"],
                    call.Headers["cercano-ownership-epoch"], call.Status));
                Assert.Equal(identity.Host, call.Headers["cercano-host-instance"]);
                Assert.Equal(secret, call.Headers["x-cercano-development-token"]);
                Assert.NotEqual(activeTerminal, call.Headers["cercano-terminal-attachment"]);
                Assert.DoesNotContain("cercano-takeover-terminal", call.Headers.Keys);
            }
            else Assert.Empty(calls);
            Assert.Equal(mutationStatus == StatusCode.OK, confirmed);
            var acquire = Assert.Single(agent.AcquireCalls);
            Assert.Equal(identity, acquire.Request.Target);
            Assert.Equal(new Wire.LifecycleOwner { Conversation = Target }, acquire.Request.Owner);
            Assert.Equal(2, acquire.Headers.Count);
            Assert.Equal(identity.Host, acquire.Headers["x-cercano-development-host"]);
            Assert.Equal(secret, acquire.Headers["x-cercano-development-token"]);
            var listed = await session.ListAsync(token);
            Assert.Equal(!archive && confirmed ? NewTitle : OriginalTitle, listed.Single(c => c.Id == Target).Title);
            if (archive)
            {
                Assert.Equal(confirmed, vm.Chats.Single(c => c.Id == Target).Archived);
                Assert.Equal(confirmed, listed.Single(c => c.Id == Target).Archived);
                Assert.Equal(confirmed, (await session.ReadChatAsync(Target, token))!.Archived);
                Assert.True(await session.SetChatArchivedAsync(Active, false, token));
                var restore = agent.ArchiveCalls.Last();
                Assert.Equal((Active, false), (restore.Request.ConversationId, restore.Request.Archived));
                Assert.Equal(activeTerminal, restore.Headers["cercano-terminal-attachment"]);
            }
            Assert.Equal("Owner A", listed.Single(c => c.Id == Active).Title);
            // The original transport still has the same valid terminal binding.
            Assert.True(await session.RenameAsync(Active, "Owner A", token));
            Assert.Equal(activeTerminal, agent.RenameCalls.Last().Headers["cercano-terminal-attachment"]);
            Assert.Single(agent.AcquireCalls);
            Assert.Same(selected, vm.Selected);
        }
        finally
        {
            await timeout.CancelAsync();
            Directory.Delete(root, true);
        }
    }
}
