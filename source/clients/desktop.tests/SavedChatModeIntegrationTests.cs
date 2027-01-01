using System.Diagnostics;
using System.Text.Json;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

// The real session against a real chat-bound Go host started after the runs were saved. Needs the
// Go toolchain; the host is TestDesktopPauseFixture in source/server/cmd/cercano.
[Collection("Credential environment")]
public sealed class SavedChatModeIntegrationTests(OwnerLookupIntegrationTests.Hosts hosts)
    : IClassFixture<OwnerLookupIntegrationTests.Hosts>
{
    [Fact]
    public async Task TheListCarriesModesAndOlderAgentsLeaveThemUnknown()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, conversations:
        [
            new() { Id = "old", Title = "From an older agent" },
            new() { Id = "run", SessionProfile = "autonomous" },
            new() { Id = "plan", SessionProfile = "plan" },
            new() { Id = "default", SessionProfile = "default" }
        ]);
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        var chats = await session.ListAsync(timeout.Token);
        Assert.Equal(["", "autonomous", "plan", ""], chats.Select(c => c.Profile));
        // Older clients skip the new field; older agents never send it.
        Assert.Equal(13, Wire.Conversation.SessionProfileFieldNumber);
    }

    [Fact]
    public async Task UnopenedChatsShowTheirSavedModeAfterRestart()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var process = Process.Start(new ProcessStartInfo(hosts.Binary)
        {
            ArgumentList = { "-test.run=^TestDesktopPauseFixture$", "-test.timeout=60s" },
            Environment = { ["CERCANO_DESKTOP_PAUSE"] = "1", ["CERCANO_DISABLE_CREDENTIALS"] = "1" },
            WorkingDirectory = hosts.Root, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            string? line;
            var log = "";
            while ((line = await process.StandardOutput.ReadLineAsync(timeout.Token)) != null && !line.StartsWith("READY "))
                log += line + "\n";
            Assert.True(line != null, log);
            var ready = JsonSerializer.Deserialize<Dictionary<string, string>>(line[6..])!;
            using (var session = await AgentSession.AttachPinnedAsync(ready["selection"], timeout.Token))
            {
                var vm = new WorkspaceViewModel { LateTitleDelays = [] };
                await vm.LoadAsync(session, session.Address, timeout.Token);
                await vm.HistoryLoaded.WaitAsync(timeout.Token);

                // The host owns only "mine"; the other chats are never opened or taken over.
                Assert.Equal("mine", session.PinnedConversation);
                Assert.Equal(ChatMode.Autonomous, vm.ChatModeOf("background"));
                Assert.Equal(ChatMode.Autonomous, vm.ChatModeOf("resumed"));
                Assert.Equal(ChatMode.Default, vm.ChatModeOf("completed"));
                Assert.Equal("mine", vm.Selected?.Id);
                await vm.RefreshMetadataAsync().WaitAsync(timeout.Token);
                Assert.Equal(ChatMode.Autonomous, vm.ChatModeOf("background"));
            }
            process.StandardInput.Close();
            log = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(process.ExitCode == 0, log + await errors);
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
        }
    }
}
