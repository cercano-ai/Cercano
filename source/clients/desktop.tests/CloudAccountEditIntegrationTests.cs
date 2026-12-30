using System.Diagnostics;
using Grpc.Net.Client;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

// The real desktop session against the real Go agent. Needs the Go toolchain; the host is
// TestDesktopAccountsFixture in source/server/cmd/cercano, which also checks after the edits
// that the credentials, routes and connection fields are unchanged.
[Collection("Credential environment")]
public sealed class CloudAccountEditIntegrationTests(OwnerLookupIntegrationTests.Hosts hosts)
    : IClassFixture<OwnerLookupIntegrationTests.Hosts>
{
    [Fact]
    public async Task RenamesAndSavesModelsWithoutTouchingTheConnection()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var process = Process.Start(new ProcessStartInfo(hosts.Binary)
        {
            ArgumentList = { "-test.run=^TestDesktopAccountsFixture$", "-test.timeout=60s" },
            Environment = { ["CERCANO_DESKTOP_ACCOUNTS"] = "1" },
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
            var address = line[6..];
            using (var session = await AgentSession.AttachAsync(address, timeout.Token))
            {
                ICloudAccountEdit edit = session;
                async Task<CloudAccount> Work() => (await session.AccountsAsync(timeout.Token)).Single(a => a.Name == "work");

                var original = await Work();
                Assert.Equal("work", original.DisplayName);
                Assert.Equal("small-model", original.Quality!.Light.Selected);
                Assert.Equal("", original.Quality.Premium.Selected);
                Assert.NotEmpty(original.Quality.Premium.Recommended);

                Assert.Equal(CloudEditResult.Saved, await edit.RenameAccountAsync("work", " Client A ", timeout.Token));
                Assert.Equal(CloudEditResult.Rejected, await edit.RenameAccountAsync("work", "OTHER", timeout.Token));
                Assert.Equal(CloudEditResult.Changed, await edit.RenameAccountAsync("missing", "New", timeout.Token));
                var renamed = await Work();
                Assert.Equal("Client A", renamed.DisplayName);
                Assert.Equal(original.Quality, renamed.Quality);
                Assert.True(renamed.Active);
                Assert.Equal("Client A", (await session.ReadRoutesAsync(timeout.Token)).Profiles.Single(p => p.Name == "work").ProfileLabel);

                var draft = original.Quality with
                {
                    Premium = original.Quality.Premium with { Selected = "large-model" },
                    Light = original.Quality.Light with { Selected = "" }
                };
                var saved = await edit.SaveQualityAsync("work", original.Quality, draft, timeout.Token);
                Assert.True(saved is CloudEditResult.Saved or CloudEditResult.NotApplied, saved.ToString());
                Assert.Equal(draft, (await Work()).Quality);

                // Another client changed the models after this page was loaded.
                Assert.Equal(CloudEditResult.Changed, await edit.SaveQualityAsync("work", original.Quality, original.Quality, timeout.Token));
                Assert.Equal(draft, (await Work()).Quality);

                using var channel = GrpcChannel.ForAddress("http://" + address);
                var profile = (await new Wire.Agent.AgentClient(channel).GetCloudProfilesAsync(new(), cancellationToken: timeout.Token))
                    .Profiles.Single(p => p.Name == "work");
                Assert.True(profile.HasKey);
                Assert.Equal("image-model", profile.ModelChoices.ImageModel);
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

    [Fact]
    public async Task RefusesIsolatedSessionsAndBlankNamesWithoutAnRpc()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var none = new CloudQuality(new("", ""), new("", ""), new("", ""));
        using (new AgentSessionTests.CredentialEnvironment("1"))
        {
            await using var agent = await LoopbackAgent.StartAsync(timeout.Token, credentialsDisabled: true);
            using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.RenameAccountAsync("work", "New", timeout.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.SaveQualityAsync("work", none, none, timeout.Token));
            Assert.Equal(LoopbackAgent.PolicyPath, Assert.Single(agent.Calls));
        }
        using (new AgentSessionTests.CredentialEnvironment(null))
        {
            await using var agent = await LoopbackAgent.StartAsync(timeout.Token);
            using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
            await Assert.ThrowsAsync<ArgumentException>(() => session.RenameAccountAsync(" ", "New", timeout.Token));
            Assert.Empty(agent.Calls);
        }
    }
}
