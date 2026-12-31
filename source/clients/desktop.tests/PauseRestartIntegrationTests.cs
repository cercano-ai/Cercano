using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Cercano.Desktop.Tests;

// The real session against a real Go host whose store already holds paused runs. Needs the Go
// toolchain; the host is TestDesktopPauseFixture in source/server/cmd/cercano.
[Collection("Credential environment")]
public sealed class PauseRestartIntegrationTests(OwnerLookupIntegrationTests.Hosts hosts)
    : IClassFixture<OwnerLookupIntegrationTests.Hosts>
{
    [Fact]
    public async Task PausedChatsNeedInputAfterRestartUntilAnswered()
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
                Assert.Equal(["background", "mine"], Waiting(vm));

                vm.Draft = "West";
                Assert.True(vm.CanSend);
                await vm.Send().WaitAsync(timeout.Token);
                Assert.Contains(Enumerable.Range(0, vm.Transcript.Count), i => vm.Transcript[i].Text.Contains("West it is."));
                Assert.Equal(["background"], Waiting(vm));
                await vm.RefreshMetadataAsync().WaitAsync(timeout.Token);
                Assert.Equal(["background"], Waiting(vm));
                Assert.False((await session.ListAsync(timeout.Token)).Single(c => c.Id == "mine").Paused);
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

    private static string[] Waiting(WorkspaceViewModel vm)
    {
        Assert.Equal(4, vm.Chats.Count());
        return vm.Chats.Select(c => c.Id).Where(vm.NeedsInput).Order().ToArray();
    }
}
