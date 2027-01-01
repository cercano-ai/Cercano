using System.Diagnostics;
using System.Text.Json;
using Grpc.Core;
using Xunit;

namespace Cercano.Desktop.Tests;

// The real session against a real chat-bound Go host. Needs the Go toolchain; the host
// is TestSavedHistoryFixture in source/server/cmd/cercano.
[Collection("Credential environment")]
public sealed class SavedHistoryIntegrationTests(OwnerLookupIntegrationTests.Hosts hosts)
    : IClassFixture<OwnerLookupIntegrationTests.Hosts>
{
    [Fact]
    public async Task ReadersGetMessagesAndOnlyTheOwnerGetsToolData()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var process = Process.Start(new ProcessStartInfo(hosts.Binary)
        {
            ArgumentList = { "-test.run=^TestSavedHistoryFixture$", "-test.timeout=60s" },
            Environment = { ["CERCANO_SAVED_HISTORY_FIXTURE"] = "1", ["CERCANO_DISABLE_CREDENTIALS"] = "1" },
            WorkingDirectory = hosts.Root, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            string? line;
            var log = "";
            while ((line = await process.StandardOutput.ReadLineAsync(token)) != null && !line.StartsWith("READY "))
                log += line + "\n";
            Assert.True(line != null, log);
            var selection = JsonSerializer.Deserialize<Dictionary<string, string>>(line[6..])!["selection"];

            using (var owner = await AgentSession.AttachPinnedAsync(selection, token))
            using (var viewer = await AgentSession.AttachPinnedAsync(selection, token, observe: true))
            {
                async Task<string> History(string chat)
                {
                    var wire = "";
                    await foreach (var page in owner.ReadHistoryAsync(chat, token)) wire += string.Concat(page.Turns);
                    return wire;
                }

                // The viewer reads the chat beside its owner, without tool data.
                var seen = await viewer.Snapshot(token);
                Assert.Equal(["question in mine", "checking in mine", "answer in mine"], seen.Turns.Select(t => t.Body));
                Assert.DoesNotContain("SECRET", seen.ToString());
                Assert.DoesNotContain("Bash", seen.ToString());

                // The owner keeps everything in its own chat and that chat's sub-agent.
                Assert.Contains("SECRET", await History("mine"));
                Assert.Contains("SECRET", string.Concat(await owner.ReviewTurnsAsync("mine", token)));
                Assert.Contains("SECRET", string.Concat(await owner.ReadChildTurnsAsync("mine", "child", token)));

                // The recap is written from private history, so only the controlled chat has one.
                var listed = await owner.ListAsync(token);
                Assert.Equal("recap SECRET mine", listed.Single(c => c.Id == "mine").Recap);
                Assert.Equal("", listed.Single(c => c.Id == "other").Recap);
                Assert.Equal("recap SECRET mine", await owner.ReadRecapAsync("mine", token));
                Assert.Equal("", await owner.ReadRecapAsync("other", token));

                // The same client is only a reader of another saved chat.
                var other = await History("other");
                Assert.Contains("answer in other", other);
                foreach (var hidden in new[] { "SECRET", "U0VDUkVU", "Bash", "call-other" }) Assert.DoesNotContain(hidden, other);

                // The window shows that chat's messages and no blank or tool rows.
                var vm = new WorkspaceViewModel { LateTitleDelays = [] };
                await vm.LoadAsync(owner, owner.Address, token);
                await vm.HistoryLoaded.WaitAsync(token);
                Assert.Contains(Enumerable.Range(0, vm.Transcript.Count), i => vm.Transcript[i].Kind == TranscriptKind.Tool);
                vm.Selected = vm.Chats.Single(c => c.Id == "other");
                await vm.HistoryLoaded.WaitAsync(token);
                Assert.Equal(["question in other", "checking in other", "answer in other"],
                    Enumerable.Range(0, vm.Transcript.Count).Select(i => vm.Transcript[i].Text));

                // Another client takes control: the replaced one can no longer read.
                vm.Selected = vm.Chats.Single(c => c.Id == "mine");
                await vm.HistoryLoaded.WaitAsync(token);
                Assert.Equal("recap SECRET mine", vm.Recap);
                vm.ShowSuggestion("mine", "private suggestion");
                Assert.Equal("private suggestion", vm.Suggestion);
                using var next = await AgentSession.AttachPinnedAsync(selection, token, takeover: _ => Task.FromResult(true));
                var refused = await Assert.ThrowsAsync<RpcException>(() => History("mine"));
                Assert.Equal(StatusCode.PermissionDenied, refused.StatusCode);
                Assert.Contains("SECRET", string.Concat(await next.ReviewTurnsAsync("mine", token)));
                while (vm.HasRecap || vm.Suggestion.Length != 0) await Task.Delay(20, token);
                await vm.RefreshMetadataAsync();
                Assert.All(vm.Chats, c => Assert.Equal("", c.Recap));
                Assert.Equal("", await owner.ReadRecapAsync("mine", token));
                Assert.Equal("recap SECRET mine", await next.ReadRecapAsync("mine", token));
            }
            process.StandardInput.Close();
            log = await process.StandardOutput.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            Assert.True(process.ExitCode == 0, log + await errors);
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
        }
    }
}
