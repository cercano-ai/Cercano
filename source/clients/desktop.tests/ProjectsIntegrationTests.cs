using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;

namespace Cercano.Desktop.Tests;

// The desktop project adapter against the real Go projects_rpc handlers. Needs the Go
// toolchain; the host is TestDesktopProjectsFixture in source/server/cmd/cercano.
// Loopback only, temporary HOME and store, synthetic chats, credentials disabled.
[Collection("Credential environment")]
public sealed class ProjectsIntegrationTests(ProjectsIntegrationTests.Host host)
    : IClassFixture<ProjectsIntegrationTests.Host>
{
    private sealed class UnixFactAttribute : FactAttribute
    {
        public UnixFactAttribute()
        {
            if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
                Skip = "The Go fixture host is built for macOS or Linux.";
        }
    }

    private sealed class Running(Process process, Task<string> errors, Dictionary<string, string> ready) : IAsyncDisposable
    {
        internal Dictionary<string, string> Ready { get; } = ready;
        internal string Address => Ready["address"];

        // Closes stdin so the fixture verifies the store and exits; returns its FINAL line.
        internal async Task<string> FinishAsync(CancellationToken token)
        {
            process.StandardInput.Close();
            var log = await process.StandardOutput.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            Assert.True(process.ExitCode == 0, log + await errors);
            return log.Split('\n').Single(l => l.StartsWith("FINAL "))[6..];
        }

        public ValueTask DisposeAsync()
        {
            if (!process.HasExited) process.Kill(true);
            process.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private async Task<Running> StartAsync(string mode, IsolatedHome home, CancellationToken token)
    {
        var process = Process.Start(new ProcessStartInfo(host.Binary)
        {
            ArgumentList = { "-test.run=^TestDesktopProjectsFixture$", "-test.timeout=120s" },
            Environment =
            {
                ["CERCANO_DESKTOP_PROJECTS"] = mode, ["CERCANO_DISABLE_CREDENTIALS"] = "1",
                ["HOME"] = home.Folder.FullName, ["USERPROFILE"] = home.Folder.FullName,
                ["CERCANO_CONVERSATIONS_DB"] = "",
            },
            WorkingDirectory = host.Root, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        var errors = process.StandardError.ReadToEndAsync();
        string? line;
        var log = "";
        while ((line = await process.StandardOutput.ReadLineAsync(token)) != null && !line.StartsWith("READY "))
            log += line + "\n";
        if (line == null)
        {
            process.Dispose();
            Assert.Fail(log + await errors);
        }
        var running = new Running(process, errors, JsonSerializer.Deserialize<Dictionary<string, string>>(line[6..])!);
        Assert.StartsWith("127.0.0.1:", running.Address);
        return running;
    }

    private static async Task<WorkspaceViewModel> Load(AgentSession session, string address)
    {
        var vm = new WorkspaceViewModel { LateTitleDelays = [] };
        await vm.LoadAsync(session, address, default);
        await vm.HistoryLoaded;
        await vm.RefreshProjectsAsync();
        return vm;
    }

    [UnixFact]
    public async Task CreateRefreshMoveUndoAndStaleAgainstRealHandlers()
    {
        using var home = new IsolatedHome();
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var agent = await StartAsync("current", home, timeout.Token);
        using var first = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        using var second = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        var a = await Load(first, agent.Address);
        var b = await Load(second, agent.Address);

        // Empty store: supported, no projects, both synthetic chats Unfiled.
        Assert.Equal(ProjectSupport.Supported, a.ProjectSupport);
        Assert.Empty(a.Projects.Projects);
        Assert.Empty(a.Projects.Membership);
        Assert.Null(a.ProjectUndoLabel);
        var chatsBefore = a.Chats.Select(c => (c.Id, c.Project)).OrderBy(c => c.Id).ToArray();
        Assert.Equal([("synthetic-a", agent.Ready["alpha"]), ("synthetic-b", agent.Ready["beta"])], chatsBefore);

        // Create: an empty project is listed independently of chat history.
        Assert.Equal(ProjectOutcome.Applied, await a.ChangeProjectsAsync(ProjectChange.Create("Synthetic Alpha", agent.Ready["fresh"])));
        var alpha = Assert.Single(a.Projects.Projects);
        Assert.Equal(("Synthetic Alpha", agent.Ready["fresh"], 0), (alpha.Name, alpha.DefaultDir, alpha.MemberCount));
        Assert.Equal("Undo Create project “Synthetic Alpha”", a.ProjectUndoLabel);

        // Refresh: the other client sees the new empty project.
        Assert.True(await b.RefreshProjectsAsync());
        Assert.Equal(alpha, Assert.Single(b.Projects.Projects));
        Assert.Equal(a.Projects.Revision, b.Projects.Revision);

        // Move from the other client; the first picks up membership and counts on refresh.
        Assert.Equal(ProjectOutcome.Applied, await b.ChangeProjectsAsync(ProjectChange.Move("synthetic-a", alpha.Id)));
        Assert.Null(a.Projects.ProjectOf("synthetic-a"));
        Assert.True(await a.RefreshProjectsAsync());
        Assert.Equal(alpha.Id, a.Projects.ProjectOf("synthetic-a"));
        Assert.Equal(1, Assert.Single(a.Projects.Projects).MemberCount);
        Assert.NotNull(a.ProjectUndoLabel);
        Assert.Equal(b.ProjectUndoLabel, a.ProjectUndoLabel); // one shared history

        // Stale write: b has not seen a's next change and sends an old revision.
        Assert.Equal(ProjectOutcome.Applied, await a.ChangeProjectsAsync(ProjectChange.Move("synthetic-b", alpha.Id)));
        var revision = a.Projects.Revision;
        Assert.Equal(ProjectOutcome.Stale, await b.ChangeProjectsAsync(ProjectChange.Create("Synthetic Beta")));
        Assert.Equal(WorkspaceViewModel.ProjectsStale, b.Status);
        Assert.False(b.HasPendingProjectRetry);
        Assert.Equal(revision, b.Projects.Revision); // refreshed, nothing saved
        Assert.Single(b.Projects.Projects);
        Assert.Equal(alpha.Id, b.Projects.ProjectOf("synthetic-b"));

        // Stale Undo: a's label targets its move, but b then moves a chat back.
        Assert.Equal(ProjectOutcome.Applied, await b.ChangeProjectsAsync(ProjectChange.Move("synthetic-a", null)));
        Assert.Equal(ProjectOutcome.Stale, await a.UndoProjectAsync());
        Assert.Null(a.Projects.ProjectOf("synthetic-a")); // refreshed to b's change, nothing undone
        Assert.Equal(alpha.Id, a.Projects.ProjectOf("synthetic-b"));

        // Undo the newest action (b's move to Unfiled) with its label.
        var label = a.ProjectUndoLabel;
        Assert.False(string.IsNullOrEmpty(label));
        Assert.Equal(ProjectOutcome.Applied, await a.UndoProjectAsync());
        Assert.Equal(alpha.Id, a.Projects.ProjectOf("synthetic-a"));
        Assert.Equal(2, Assert.Single(a.Projects.Projects).MemberCount);
        Assert.NotEqual(label, a.ProjectUndoLabel);

        // New project chat in the project's default directory.
        var created = await a.CreateProjectChatAsync(alpha.Id);
        Assert.Equal(ProjectOutcome.Applied, created.Outcome);
        Assert.Equal(agent.Ready["fresh"], created.WorkDir);
        Assert.Equal(alpha.Id, a.Projects.ProjectOf(created.ConversationId!));
        Assert.Contains(a.Chats, c => c.Id == created.ConversationId && c.Project == agent.Ready["fresh"]);

        // Filing never re-pathed existing chats (client view; the fixture checks the store).
        Assert.True(await b.RefreshProjectsAsync());
        Assert.Equal(3, b.Projects.Projects.Single().MemberCount);
        Assert.Equal(chatsBefore, a.Chats.Where(c => c.Id.StartsWith("synthetic-"))
            .Select(c => (c.Id, c.Project)).OrderBy(c => c.Id).ToArray());

        var final = JsonDocument.Parse(await agent.FinishAsync(timeout.Token)).RootElement;
        Assert.Equal(1, final.GetProperty("projects").GetInt32());
        Assert.Equal(3, final.GetProperty("memberships").EnumerateObject().Count());
    }

    [UnixFact]
    public async Task OlderAgentFallsBackWithoutSaving()
    {
        using var home = new IsolatedHome();
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var agent = await StartAsync("older", home, timeout.Token);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        var vm = await Load(session, agent.Address);

        Assert.Equal(ProjectSupport.Unsupported, vm.ProjectSupport);
        var chats = vm.Chats.Select(c => (c.Id, c.Project)).OrderBy(c => c.Id).ToArray();
        Assert.Equal([("synthetic-a", agent.Ready["alpha"]), ("synthetic-b", agent.Ready["beta"])], chats);
        Assert.Equal(ProjectOutcome.Unsupported, await vm.ChangeProjectsAsync(ProjectChange.Create("Synthetic Alpha")));
        Assert.Equal(WorkspaceViewModel.ProjectsUnsupported, vm.Status);
        Assert.Equal(ProjectOutcome.Unsupported, await vm.ChangeProjectsAsync(ProjectChange.Move("synthetic-a", "p")));
        Assert.Equal(ProjectOutcome.Unsupported, await vm.UndoProjectAsync());
        Assert.Equal(ProjectOutcome.Unsupported, (await vm.CreateProjectChatAsync("p")).Outcome);
        Assert.False(vm.HasPendingProjectRetry);
        Assert.Null(vm.ProjectUndoLabel);
        Assert.Equal(chats, vm.Chats.Select(c => (c.Id, c.Project)).OrderBy(c => c.Id).ToArray());
        Assert.Contains(vm.Sidebar, e => e.ProjectHeader); // folder navigation remains

        var final = JsonDocument.Parse(await agent.FinishAsync(timeout.Token)).RootElement;
        Assert.Equal(0, final.GetProperty("projects").GetInt32());
    }

    public sealed class Host : IAsyncLifetime
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("cercano-projects-host-").FullName;
        internal string Binary => Path.Combine(Root, "projects.test");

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
