using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Cercano.Desktop.Tests;

// The real session and workspace against three real agent processes over one saved store. The host
// is TestDesktopNewChatFixture in source/server/cmd/cercano; its first reply asks to approve a plan.
[Collection("Credential environment")]
public sealed class PlanningRestartIntegrationTests(OwnerLookupIntegrationTests.Hosts hosts)
    : IClassFixture<OwnerLookupIntegrationTests.Hosts>
{
    [Fact]
    public async Task PlanningAndItsSidebarModeSurviveRestartUntilExit()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var state = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var chat = "";
            // The agent dies while the plan approval waits for an answer.
            await WithAgent(state, async (session, vm) =>
            {
                vm.Draft = "Plan it"; // the first message creates the chat
                _ = vm.Send();
                await Until(() => vm.CurrentPrompt != null, timeout.Token);
                chat = vm.Selected!.Id;
                await vm.SetProfileAsync("plan");
                Assert.Equal("PLAN", vm.ProfileLabel);
            }, timeout.Token);

            await WithAgent(state, async (session, vm) =>
            {
                Assert.Equal(ChatMode.Planning, vm.ChatModeOf(chat)); // from the list, before it is opened
                vm.Selected = vm.Chats.Single(c => c.Id == chat);
                await vm.HistoryLoaded.WaitAsync(timeout.Token);
                Assert.Equal("plan", (await session.ReadProfileAsync(chat, timeout.Token)).Active);
                Assert.Null(vm.CurrentPrompt);
                Assert.False(vm.IsChatWorking(chat));
                // An ordinary agent's saved chats are read-only in the window, so exit as another client would.
                Assert.True(await session.SetProfileAsync(chat, "default", timeout.Token));
                await vm.RefreshMetadataAsync().WaitAsync(timeout.Token);
                Assert.Equal(ChatMode.Default, vm.ChatModeOf(chat));
            }, timeout.Token);

            await WithAgent(state, async (session, vm) =>
            {
                Assert.Contains(vm.Chats, c => c.Id == chat);
                Assert.Equal(ChatMode.Default, vm.ChatModeOf(chat));
                Assert.Equal("", (await session.ReadProfileAsync(chat, timeout.Token)).Active);
            }, timeout.Token);
        }
        finally { Directory.Delete(state, true); }
    }

    private async Task WithAgent(string state, Func<AgentSession, WorkspaceViewModel, Task> run, CancellationToken token)
    {
        using var process = Process.Start(new ProcessStartInfo(hosts.Binary)
        {
            ArgumentList = { "-test.run=^TestDesktopNewChatFixture$", "-test.timeout=60s" },
            Environment = { ["CERCANO_DESKTOP_NEW_CHAT"] = "plain", ["CERCANO_DESKTOP_NEW_CHAT_STATE"] = state, ["CERCANO_DISABLE_CREDENTIALS"] = "1" },
            WorkingDirectory = hosts.Root, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        try
        {
            _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
            string? line;
            var log = "";
            while ((line = await process.StandardOutput.ReadLineAsync(token)) != null && !line.StartsWith("READY "))
                log += line + "\n";
            Assert.True(line != null, log);
            var ready = JsonSerializer.Deserialize<Dictionary<string, string>>(line[6..])!;
            using var session = await AgentSession.AttachAsync(ready["address"], token);
            var vm = new WorkspaceViewModel { LateTitleDelays = [] };
            await vm.LoadAsync(session, session.Address, token);
            await vm.HistoryLoaded.WaitAsync(token);
            await run(session, vm);
            process.Kill(true); // no clean shutdown
            await process.WaitForExitAsync(token);
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
        }
    }

    private static async Task Until(Func<bool> ready, CancellationToken token)
    {
        while (!ready()) await Task.Delay(10, token);
    }
}
