using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;

namespace Cercano.Desktop.Tests;

// The desktop client against real Go hosts. Needs the Go toolchain; the hosts are
// TestDesktopOwnerLookupFixture in source/server/cmd/cercano.
[Collection("Credential environment")]
public sealed class OwnerLookupIntegrationTests(OwnerLookupIntegrationTests.Hosts hosts)
    : IClassFixture<OwnerLookupIntegrationTests.Hosts>
{
    private sealed class UnixTheoryAttribute : TheoryAttribute
    {
        public UnixTheoryAttribute()
        {
            if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
                Skip = "Pinned sessions require private Unix token files on macOS or Linux.";
        }
    }

    [UnixTheory]
    [InlineData("live", "chat", "a")]
    [InlineData("own-host", "chat", "a")]
    [InlineData("unowned", "fresh", "b")]
    [InlineData("same-host", "home", "b")]
    [InlineData("mismatch", "chat", null)]
    [InlineData("old-server", "chat", null)]
    public async Task ReopensWithoutDisturbingTheLiveOwner(string mode, string chat, string? expected)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var process = Process.Start(new ProcessStartInfo(hosts.Binary)
        {
            ArgumentList = { "-test.run=^TestDesktopOwnerLookupFixture$", "-test.timeout=60s" },
            Environment = { ["CERCANO_DESKTOP_OWNER_LOOKUP"] = mode, ["CERCANO_DISABLE_CREDENTIALS"] = "1" },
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
            using var session = await AgentSession.AttachPinnedAsync(ready["selection"], timeout.Token);
            var takeovers = 0;
            Task<AgentSession> Reopen() => session.ReopenAsync(chat,
                _ => throw new Xunit.Sdk.XunitException("Termination offered"), timeout.Token,
                _ => { takeovers++; return Task.FromResult(true); });
            AgentSession? reopened = null;
            Exception? failure = null;
            try { reopened = await Reopen(); }
            catch (Exception error) when (error is not Xunit.Sdk.XunitException) { failure = error; }
            using (reopened)
            {
                if (expected == null) Assert.NotNull(failure);
                else
                {
                    Assert.Null(failure);
                    Assert.Equal(ready[expected], reopened!.Address);
                    Assert.Equal(chat, reopened.PinnedConversation);
                    // Send waits only where a reply may be running: on another host, or
                    // after taking over from another client. This client's own host,
                    // attached without a takeover, has no other client and sends at once.
                    Assert.Equal(mode is "live" or "same-host", reopened.ReconnectedToLiveOwner);
                }
                // Only the chat this client already has open is attached to a terminal.
                Assert.Equal(mode == "same-host" ? 1 : 0, takeovers);
                process.StandardInput.Close();
                log = await process.StandardOutput.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                Assert.True(process.ExitCode == 0, log + await errors);
            }
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
        }
    }

    public sealed class Hosts : IAsyncLifetime
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory().FullName;
        internal string Binary => Path.Combine(Root, "hosts.test");

        public async Task InitializeAsync()
        {
            if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
            using var build = Process.Start(new ProcessStartInfo("go")
            {
                ArgumentList = { "test", "-c", "-o", Binary, "./cmd/cercano" },
                WorkingDirectory = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "../../server")),
                RedirectStandardError = true
            })!;
            var errors = await build.StandardError.ReadToEndAsync();
            await build.WaitForExitAsync();
            Assert.True(build.ExitCode == 0, errors);
        }

        public Task DisposeAsync()
        {
            Directory.Delete(Root, true);
            return Task.CompletedTask;
        }

        private static string Here([CallerFilePath] string path = "") => path;
    }
}
