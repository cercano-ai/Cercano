using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Cercano.Desktop.Tests;

// The real session and workspace against real Go hosts: accept a plan in a new chat, answer it there, watch it
// live and find it after a restart. The hosts are TestDesktopNewChatFixture in source/server/cmd/cercano.
[Collection("Credential environment")]
public sealed class NewChatIntegrationTests(OwnerLookupIntegrationTests.Hosts hosts)
    : IClassFixture<OwnerLookupIntegrationTests.Hosts>
{
    [Fact]
    public Task AnswersAndStreamsTheNewChatWithoutSendingToIt() => WithState(async (state, token) =>
    {
        await using var host = await Host.StartAsync(hosts, "pinned", state, token);
        using var session = await host.ConnectAsync(token);
        var vm = await LoadAsync(session, token);
        try
        {
            var (parent, child, turn) = await AcceptAsync(vm, host, token);
            await Until(() => vm.NeedsInput(child), vm);
            Assert.False(vm.NeedsInput(parent));
            Assert.Equal(parent, vm.Selected!.Id);
            Assert.Null(vm.CurrentPrompt);
            await turn;

            vm.CurrentExecution!.Open();
            await vm.HistoryLoaded;
            Assert.Equal(child, vm.Selected!.Id);
            await Until(() => vm.CurrentPrompt != null, vm);
            Assert.Equal(1, Count(vm, "Reading the plan."));
            var worktree = host.Values["project"] + "-big-change";
            Assert.False(File.Exists(Path.Combine(worktree, "done.txt")));
            var first = vm.CurrentPrompt!;
            await first.AllowOnce();
            await first.AllowOnce();
            await Until(() => vm.CurrentPrompt is { } next && next != first, vm);
            Assert.True(File.Exists(Path.Combine(worktree, "done.txt")));
            Assert.False(File.Exists(Path.Combine(host.Values["project"], "done.txt")));
            Assert.Equal(1, Count(vm, "Finished the work."));
            await vm.CurrentPrompt!.AllowOnce();

            // The last reply is held halfway, so this text can only have arrived live.
            await Until(() => Count(vm, "First half") == 1, vm);
            Assert.Equal(0, Count(vm, "second half"));
            Assert.True(vm.IsChatWorking(child));
            Assert.Null(vm.CurrentPrompt);
            File.WriteAllText(Path.Combine(state, "release"), "");
            await Until(() => vm.CurrentExecution!.Status == "Autonomous run ended" && Count(vm, "First half and second half.") == 1, vm);
            Assert.Equal(1, Count(vm, "First half"));
            Assert.Equal(1, Count(vm, "Reading the plan."));
            Assert.False(vm.IsChatWorking(child));
            Assert.Equal(0, Count(vm, "Stopped")); // no turn was sent to answer
        }
        finally { vm.DisposeRetainedSessions(); }
    });

    // The window closes while the run waits for an answer; the host keeps it.
    [Fact]
    public Task AReopenedPinnedWindowFindsAndAnswersTheRun() => WithState(async (state, token) =>
    {
        await using var host = await Host.StartAsync(hosts, "pinned", state, token);
        string child;
        using (var session = await host.ConnectAsync(token))
        {
            var vm = await LoadAsync(session, token);
            (_, child, var turn) = await AcceptAsync(vm, host, token);
            await Until(() => vm.NeedsInput(child), vm);
            await turn;
            foreach (var kept in vm.RetainedSessions.OfType<AgentSession>())
                await Assert.ThrowsAsync<Grpc.Core.RpcException>(() => kept.ReleaseAsync(token));
            vm.DisposeRetainedSessions();
        }
        using var again = await host.ConnectAsync(token);
        using var reopened = await again.ReopenAsync(child, _ => throw new Xunit.Sdk.XunitException("Termination offered"), token); // Resume chat
        var restored = await LoadAsync(reopened, token);
        await Until(() => restored.CurrentPrompt != null, restored);
        Assert.True(restored.NeedsInput(child));
        Assert.Equal(1, Count(restored, "Reading the plan."));
        await restored.CurrentPrompt!.AllowOnce();
        await Until(() => File.Exists(Path.Combine(host.Values["project"] + "-big-change", "done.txt")), restored);
    });

    // A helper's own grant does not cover git stash, so the owner is asked in the execution chat.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public Task AHelpersConfirmationReachesItsExecutionChat(bool allow, bool reconnect) => WithState(async (state, token) =>
    {
        await using var host = await Host.StartAsync(hosts, "nested", state, token);
        var worktree = host.Values["project"] + "-big-change";
        int Stashes()
        {
            using var git = Process.Start(new ProcessStartInfo("git")
                { ArgumentList = { "stash", "list", "--format=%H" }, WorkingDirectory = worktree, RedirectStandardOutput = true })!;
            var output = git.StandardOutput.ReadToEnd();
            git.WaitForExit();
            return output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        }
        var session = await host.ConnectAsync(token);
        AgentSession? again = null, reopened = null, opened = null;
        var vm = await LoadAsync(session, token);
        vm.AdoptChat = next => opened = (AgentSession)next;
        try
        {
            var (parent, child, turn) = await AcceptAsync(vm, host, token);
            await turn;
            vm.CurrentExecution!.Open();
            await vm.HistoryLoaded;
            await Until(() => vm.CurrentPrompt != null, vm);
            Assert.Null(vm.CurrentPrompt!.Asker);
            File.WriteAllText(Path.Combine(worktree, "wip.txt"), "unsaved");
            await vm.CurrentPrompt.AllowOnce();
            await Until(() => vm.CurrentPrompt?.Asker != null, vm);
            Assert.Contains("tidy up", vm.CurrentPrompt!.Asker);
            Assert.True(vm.NeedsInput(child));
            Assert.False(vm.NeedsInput(parent));
            Assert.Equal(0, Stashes());
            if (reconnect)
            {
                var stale = vm.CurrentPrompt;
                vm.DisposeRetainedSessions();
                opened!.Dispose();
                session.Dispose();
                await stale.AllowOnce();
                await Task.Delay(300, token);
                Assert.Equal(0, Stashes()); // still waiting: neither the disconnect nor the old window approved it
                again = await host.ConnectAsync(token);
                reopened = await again.ReopenAsync(child, _ => throw new Xunit.Sdk.XunitException("Termination offered"), token);
                vm = await LoadAsync(reopened, token);
                await Until(() => vm.CurrentPrompt?.Asker != null, vm);
            }
            var prompt = vm.CurrentPrompt!;
            await (allow ? prompt.AllowOnce() : prompt.Deny());
            await prompt.AllowOnce();
            await Until(() => !vm.NeedsInput(child), vm);
            if (allow) await Until(() => Stashes() == 1, vm);
            await Task.Delay(300, token);
            Assert.Equal(allow ? 1 : 0, Stashes());
            Assert.Equal(!allow, File.Exists(Path.Combine(worktree, "wip.txt")));
            Assert.Null(vm.CurrentPrompt);
        }
        finally
        {
            vm.DisposeRetainedSessions();
            opened?.Dispose();
            reopened?.Dispose();
            again?.Dispose();
            session.Dispose();
        }
    });

    // An agent that cannot verify a chat's owner makes no offer and refuses a client that asks anyway.
    [Fact]
    public Task AnUnboundAgentNeitherOffersNorAcceptsANewChat() => WithState(async (state, token) =>
    {
        await using var host = await Host.StartAsync(hosts, "plain", state, token);
        using var session = await host.ConnectAsync(token);
        var vm = await LoadAsync(session, token);
        vm.Transcript.DevWorkDir = host.Values["project"];
        vm.Draft = "Plan it";
        var turn = vm.Send();
        await Until(() => vm.CurrentPrompt != null, vm);
        var plan = vm.CurrentPrompt!;
        await plan.AllowOnce();
        await Until(() => vm.CurrentPrompt is { } next && next != plan, vm);
        Assert.False(vm.CurrentPrompt!.HasNewChat);
        using var channel = Grpc.Net.Client.GrpcChannel.ForAddress("http://" + host.Values["address"]);
        var legacy = new Agent.Agent.AgentClient(channel);
        var refused = await Assert.ThrowsAsync<Grpc.Core.RpcException>(async () => await legacy.ExecuteInNewChatAsync(new()
        {
            ConversationId = vm.Selected!.Id, ToolUseId = "execute", InputRequestId = "guess",
            DecisionProof = Google.Protobuf.ByteString.CopyFrom(new byte[32]), Destination = Agent.NewChatDestinationKind.ManagedWorktree
        }, cancellationToken: token));
        Assert.Equal(Grpc.Core.StatusCode.FailedPrecondition, refused.StatusCode);
        await vm.CurrentPrompt.Deny(); // the ordinary choices still work
        await turn;
        Assert.False(Directory.Exists(host.Values["project"] + "-big-change"));
    });

    // A run an older agent started stays readable, before and after a restart, but nobody can continue it.
    [Fact]
    public Task AnUnboundRunIsViewOnlyWhenReopened() => WithState(async (state, token) =>
    {
        for (var restart = 0; restart < 2; restart++)
        {
            await using var host = await Host.StartAsync(hosts, "legacy", state, token);
            using var session = await host.ConnectAsync(token);
            var vm = await LoadAsync(session, token);
            vm.Selected = vm.Chats.Single(c => c.Id == "old-run");
            await vm.HistoryLoaded;
            await Until(() => vm.CurrentExecution != null, vm);
            Assert.StartsWith("View only.", vm.CurrentExecution!.Detail);
            Assert.False(vm.CurrentExecution.CanDismiss);
            Assert.Equal(1, Count(vm, "Earlier work."));
            Assert.False(vm.IsChatWorking("old-run"));
            Assert.Null(vm.CurrentPrompt);
            vm.Draft = "continue";
            Assert.False(vm.CanSubmit);
            Assert.StartsWith("Read-only", vm.ComposerAccessStatus);
            var refused = await Assert.ThrowsAsync<Grpc.Core.RpcException>(async () =>
            {
                await foreach (var _ in session.SendAsync("old-run", "continue", token)) { }
            });
            Assert.Equal(Grpc.Core.StatusCode.FailedPrecondition, refused.StatusCode);
            vm.Selected = vm.Chats.Single(c => c.Id == "old-source");
            await vm.HistoryLoaded;
            Assert.Null(vm.CurrentExecution);
            Assert.DoesNotContain("verify", vm.ComposerAccessStatus ?? ""); // the limit is only on the run
        }
    });

    private static async Task<(string Parent, string Child, Task Turn)> AcceptAsync(WorkspaceViewModel vm, Host host, CancellationToken token)
    {
        vm.Transcript.DevWorkDir = host.Values["project"];
        vm.Draft = "Plan it";
        var turn = vm.Send();
        await Until(() => vm.CurrentPrompt != null, vm);
        var plan = vm.CurrentPrompt!;
        Assert.False(plan.HasNewChat);
        await plan.AllowOnce();
        await Until(() => vm.CurrentPrompt is { } next && next != plan, vm);
        Assert.True(vm.CurrentPrompt!.HasNewChat, "no offer");
        var parent = vm.Selected!.Id;
        await vm.CurrentPrompt.ExecuteInNewChat().WaitAsync(token);
        Assert.True(vm.CurrentExecution!.CanOpen, vm.CurrentExecution.Detail);
        return (parent, vm.Chats.Single(c => c.Id != parent).Id, turn);
    }

    private static async Task<WorkspaceViewModel> LoadAsync(AgentSession session, CancellationToken token)
    {
        var vm = new WorkspaceViewModel { LateTitleDelays = [] };
        await vm.LoadAsync(session, session.Address, token);
        vm.AcquireChat = session.IsPinned ? cancel => throw new NotSupportedException() : null;
        vm.AdoptChat = _ => { };
        await vm.HistoryLoaded.WaitAsync(token);
        return vm;
    }

    private static int Count(WorkspaceViewModel vm, string text)
    {
        var found = 0;
        for (var i = 0; i < vm.Transcript.Count; i++)
            if (vm.Transcript[i].Text.Contains(text, StringComparison.Ordinal)) found++;
        return found;
    }

    private static async Task Until(Func<bool> ready, WorkspaceViewModel vm)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(15); !ready(); await Task.Delay(10))
            if (DateTime.UtcNow >= deadline)
                Assert.Fail($"Timed out. {vm.Status} | {vm.CurrentExecution} | " +
                    string.Join(" / ", Enumerable.Range(0, vm.Transcript.Count).Select(i => vm.Transcript[i].Text)));
    }

    private static async Task WithState(Func<string, CancellationToken, Task> run)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var state = Directory.CreateTempSubdirectory().FullName;
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        using var ui = new UiThread();
        try { await ui.Run(() => run(state, timeout.Token)); }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            Directory.Delete(state, true);
        }
    }

    // The workspace expects one UI thread, as in the app.
    private sealed class UiThread : SynchronizationContext, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback, object?)> work = [];
        public UiThread() => new Thread(() =>
        {
            SetSynchronizationContext(this);
            foreach (var (call, state) in work.GetConsumingEnumerable()) call(state);
        }) { IsBackground = true }.Start();
        public override void Post(SendOrPostCallback call, object? state)
        {
            try { work.Add((call, state)); } catch (InvalidOperationException) { } // finished
        }
        public Task Run(Func<Task> body)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(async _ =>
            {
                try { await body(); done.SetResult(); }
                catch (Exception e) { done.SetException(e); }
            }, null);
            return done.Task;
        }
        public void Dispose() => work.CompleteAdding();
    }

    private sealed class Host(Process process, Dictionary<string, string> values) : IAsyncDisposable
    {
        public Dictionary<string, string> Values => values;

        public static async Task<Host> StartAsync(OwnerLookupIntegrationTests.Hosts hosts, string mode, string state, CancellationToken token)
        {
            var process = Process.Start(new ProcessStartInfo(hosts.Binary)
            {
                ArgumentList = { "-test.run=^TestDesktopNewChatFixture$", "-test.timeout=90s" },
                Environment = { ["CERCANO_DESKTOP_NEW_CHAT"] = mode, ["CERCANO_DESKTOP_NEW_CHAT_STATE"] = state, ["CERCANO_DISABLE_CREDENTIALS"] = "1" },
                WorkingDirectory = hosts.Root, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            })!;
            _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var log = "";
            while (await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (line.StartsWith("READY "))
                {
                    _ = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
                    return new(process, JsonSerializer.Deserialize<Dictionary<string, string>>(line[6..])!);
                }
                log += line + "\n";
            }
            throw new Xunit.Sdk.XunitException(log);
        }

        public Task<AgentSession> ConnectAsync(CancellationToken token) => values.TryGetValue("selection", out var selection)
            ? AgentSession.AttachPinnedAsync(selection, token) : AgentSession.AttachAsync(values["address"], token);

        public async ValueTask DisposeAsync()
        {
            process.StandardInput.Close();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await process.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException) { process.Kill(true); }
            process.Dispose();
        }
    }
}
