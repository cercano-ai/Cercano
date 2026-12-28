using System.Text.Json;
using Xunit;
using Xunit.Abstractions;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class SidebarResumeSubmissionTests(ITestOutputHelper output)
{
    [Fact]
    public async Task SubmitAfterSidebarResume()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("sidebar-resume-fixture-").FullName;
        AgentSession? owner = null;
        try
        {
            const string a = "owner-a", b = "restored-b";
            var identity = new Wire.LifecycleIdentity
            { Host = "host", Contract = "contract", Schema = 1, Build = "build", Store = Path.Combine(root, "store") };
            await using var host = await LoopbackAgent.StartAsync(token, true,
                viewer: new(new() { HostInstance = identity.Host, Contract = identity.Contract, SchemaVersion = identity.Schema }),
                conversations: [new() { Id = a, Title = "Owner A" }, new() { Id = b, Title = "Restored connectivity…" }],
                inputs: new()
                {
                    Reopen = request => new()
                    {
                        Identity = identity, Ready = true, CurrentOwner = true,
                        Owner = new() { Host = identity.Host, Conversation = request.Owner.Conversation, Epoch = "resumed" }
                    },
                    Turn = (response, _, ct) => LoopbackAgent.WriteMessageAsync(response,
                        new Wire.StreamProcessResponse { FinalResponse = new() { Output = "Done" } }, ct)
                });
            var tokenFile = Path.Combine(root, "token");
            File.WriteAllText(tokenFile, new string('a', 64));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead);
            var selection = Path.Combine(root, "owner.json");
            File.WriteAllText(selection, JsonSerializer.Serialize(new { Identity = identity, Endpoint = host.Address,
                TokenFile = tokenFile, Conversation = a, Epoch = "original" }));
            File.WriteAllText(Path.Combine(root, "current-target.json"), JsonSerializer.Serialize(new
            { Identity = identity, Endpoint = host.Address, TokenFile = tokenFile }));
            owner = await AgentSession.AttachPinnedAsync(selection, token);
            var vm = new WorkspaceViewModel
            {
                ResumeOwner = async (id, ct) => await owner!.ReopenAsync(id, _ => Task.FromResult(false), ct),
                AdoptChat = replacement => owner = (AgentSession)replacement
            };
            await vm.LoadAsync(owner, host.Address, token);
            await vm.HistoryLoaded.WaitAsync(token);
            vm.Selected = vm.Chats.Single(c => c.Id == b);
            await vm.HistoryLoaded.WaitAsync(token);
            vm.Draft = "A question for B";
            Assert.True(vm.CanResumeChat);
            await vm.ResumeChat();
            await vm.HistoryLoaded.WaitAsync(token);
            output.WriteLine($"selected={vm.Selected?.Id} pin={owner.PinnedConversation} attached={string.Join(',', host.AttachRequests.Select(r => r.ConversationId))} status={vm.Status} send={vm.CanSend} submit={vm.CanSubmit}");
            await vm.Submit();
            Assert.Equal(b, Assert.Single(host.OwnerSendRequests).ConversationId);
        }
        finally
        {
            await timeout.CancelAsync();
            owner?.Dispose();
            Directory.Delete(root, true);
        }
    }
}
