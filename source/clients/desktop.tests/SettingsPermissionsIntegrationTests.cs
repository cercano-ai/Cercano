using System.Diagnostics;
using System.Text.Json;
using Grpc.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

// The General settings controller and the real session against real Go hosts. Needs the Go
// toolchain; the hosts are TestDesktopSettingsFixture in source/server/cmd/cercano.
[Collection("Credential environment")]
public sealed class SettingsPermissionsIntegrationTests(OwnerLookupIntegrationTests.Hosts hosts)
    : IClassFixture<OwnerLookupIntegrationTests.Hosts>
{
    [Theory]
    [InlineData("limited", true, false)]
    [InlineData("legacy", true, false)]
    [InlineData("ordinary", true, true)]
    [InlineData("frozen", false, false)]
    public async Task OffersOnlyWhatTheHostAccepts(string mode, bool tools, bool everything)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var process = Process.Start(new ProcessStartInfo(hosts.Binary)
        {
            ArgumentList = { "-test.run=^TestDesktopSettingsFixture$", "-test.timeout=60s" },
            Environment = { ["CERCANO_DESKTOP_SETTINGS"] = mode, ["CERCANO_DISABLE_CREDENTIALS"] = "1" },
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
            var before = await File.ReadAllTextAsync(ready["config"], timeout.Token);
            using (var session = await AgentSession.AttachPinnedAsync(ready["selection"], timeout.Token))
            {
                var workspace = new WorkspaceViewModel();
                await workspace.LoadAsync(session, session.Address, timeout.Token);
                await workspace.HistoryLoaded.WaitAsync(timeout.Token);
                var page = new GeneralConfig(workspace, _ => { });
                await page.RefreshAsync(timeout.Token);
                Assert.True(page.State.CanWrite, page.State.Message);
                foreach (var field in new[] { "tool_loop_max_iterations", "elide_tool_results", "lossy_tool_elision" })
                    Assert.Equal(tools, page.State.CanEdit(field));
                foreach (var field in new[] { "agent_shutdown_on_last_client", "watchdog_enabled", "compaction_enabled", "keep_forever" })
                    Assert.Equal(everything, page.State.CanEdit(field));

                // Shutdown is a saved setting. It is not a restart, so a pinned ordinary host accepts it.
                var shutdown = !page.State.Values!.Shutdown!.Value;
                await page.ApplyAsync(page.State.Values with { Shutdown = shutdown });
                Assert.Equal(everything, page.State.Values!.Shutdown == shutdown);
                Assert.Equal(everything, page.State.Message.Contains("verified"));
                Assert.True(page.State.CanWrite, page.State.Message); // a refused draft is not sent

                var development = page.State.Values.Development!;
                await page.ApplyAsync(page.State.Values with { Development = development with { ToolSteps = 17, ElideResults = !development.ElideResults } });
                Assert.Equal(tools, page.State.Values!.Development!.ToolSteps == 17);
                if (tools) Assert.Contains("verified", page.State.Message);

                IGeneralConfigSession config = session;
                if (!everything)
                    await Assert.ThrowsAsync<RpcException>(() =>
                        config.UpdateGeneralConfigAsync(new() { AgentShutdownOnLastClient = "false" }, timeout.Token));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    config.UpdateGeneralConfigAsync(new() { OpenRuntime = "ollama" }, timeout.Token));
            }
            var after = await File.ReadAllTextAsync(ready["config"], timeout.Token);
            Assert.Equal(tools, after.Contains("max_iterations: 17"));
            if (!tools) Assert.Equal(before, after);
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
