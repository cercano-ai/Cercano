using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Xunit;
using static Cercano.Desktop.Tests.TaskTranscriptParityTests;

namespace Cercano.Desktop.Tests;

/// <summary>Tool detail inside sub-agent transcripts: invocation summaries and
/// on-demand exact arguments/results read by child conversation id.</summary>
public sealed class ChildToolDetailTests
{
    private const string Args = """{"cmd":["go","test","./..."]}""";

    private static Agent.TaskSubscriptionEvent Call(long seq, string id = "u", string args = Args) =>
        Progress(seq, "tool_call", JsonSerializer.Serialize(new { tool_use_id = id, tool_name = "Bash", args }));

    private static Agent.TaskSubscriptionEvent Result(long seq, string id = "u", string content = "ok", bool error = false) =>
        Progress(seq, "tool_result", JsonSerializer.Serialize(new { tool_use_id = id, tool_name = "Bash", content, is_error = error }));

    private static readonly Agent.TaskSubscriptionEvent Done = new() { SnapshotComplete = true };

    private static async Task<(WorkspaceViewModel Vm, TranscriptRows Rows)> OpenAsync(Session session, long sequence = 0)
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "fake", default);
        vm.Selected = vm.Chats.First(chat => chat.Id == "parent");
        await Until(() => vm.TaskTabs.Length == 1 && vm.TaskTabs[0].Sequence >= sequence);
        return (vm, vm.TaskTabs[0].Rows);
    }

    private static TranscriptRow[] Tools(TranscriptRows rows) =>
        Enumerable.Range(0, rows.Count).Select(i => rows[i]).Where(r => r.Kind == TranscriptKind.Tool).ToArray();

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 150 && !done(); i++) await Task.Delay(20);
        Assert.True(done());
    }

    [Fact]
    public async Task ReplayedCallReadsExactDetailOnceFromTheChildConversation()
    {
        using var session = new Session(Snapshot("running"), Call(1), Result(2), Done) { Detail = new("Bash", Args, "ok", false, 0) };
        var (vm, rows) = await OpenAsync(session, 2);
        var row = Assert.Single(Tools(rows));
        Assert.Equal("Bash · go test ./...", TranscriptPresentation.Describe(row));
        Assert.Equal("", TranscriptPresentation.Status(row)); // replayed: no duration
        Assert.Empty(session.Reads); // nothing is read before it is asked for

        vm.RequestToolDetail(row, true);
        await Until(() => row.HasDetail);
        Assert.Equal($"{Args}\nok", row.Text);
        vm.RequestToolDetail(row, false);
        Assert.Equal("Bash", row.Text);
        vm.RequestToolDetail(row, true);
        Assert.Equal($"{Args}\nok", row.Text);
        Assert.Equal(("parent", "child", "u"), Assert.Single(session.Reads));
        Assert.Null(row.Duration);
        vm.Selected = null;
    }

    [Fact]
    public async Task LiveDetailReadBeforeTheResultIsHonestThenCompletes()
    {
        using var session = new Session(Snapshot("running"), Done) { Detail = new("Bash", Args, "", false, 0) };
        var (vm, rows) = await OpenAsync(session);
        await session.PublishAsync(Call(1));
        var row = Assert.Single(Tools(rows));
        row.ToggleDetail!(row, true);
        await Until(() => row.HasDetail);
        Assert.Equal($"{Args}\n(still running, no result yet)", row.Text);

        // The progress record can arrive before the saved transcript holds the result.
        await session.PublishAsync(Result(2, content: "boom", error: true));
        await Until(() => row.Text.Contains("not in the saved transcript yet"));
        Assert.DoesNotContain("boom", row.Text);

        session.Detail = new("Bash", Args, "boom", true, 0);
        await session.PublishAsync(Progress(3, "model_response", ModelResponse("Next.")));
        await Until(() => row.Text == $"{Args}\nError: boom");
        var reads = session.Reads.Count;
        await session.PublishAsync(Progress(4, "model_response", ModelResponse("More.")));
        Assert.Equal(reads, session.Reads.Count); // settled detail is not read again
        vm.Selected = null;
    }

    [Theory]
    [InlineData(false, "", "(empty result)")]
    [InlineData(true, "ok", "(no details)")]
    public async Task MissingDataIsNamedNotInvented(bool absent, string content, string expected)
    {
        using var session = new Session(Snapshot("running"), Call(1), Result(2, content: content), Done)
        { Detail = absent ? null : new("Bash", Args, "", false, 0) };
        var (vm, rows) = await OpenAsync(session, 2);
        var row = Assert.Single(Tools(rows));
        row.ToggleDetail!(row, true);
        await Until(() => row.HasDetail);
        Assert.EndsWith(expected, row.Text);
        vm.Selected = null;
    }

    [Fact]
    public async Task ChatNotOwnedHereNeverReadsDetail()
    {
        using var session = new Session(Snapshot("running"), Call(1), Result(2), Done) { Pin = null };
        var (vm, rows) = await OpenAsync(session, 2);
        var row = Assert.Single(Tools(rows));
        row.ToggleDetail!(row, true);
        Assert.False(row.Expanded);
        Assert.Empty(session.Reads);
        Assert.Equal("Not sent. Tool detail needs your own chat.", vm.Status);
        vm.Selected = null;
    }

    [Fact]
    public async Task DetailAlreadyReadIsNotReopenedAfterOwnershipIsLost()
    {
        using var session = new Session(Snapshot("running"), Call(1), Result(2), Done) { Detail = new("Bash", Args, "ok", false, 0) };
        var (vm, rows) = await OpenAsync(session, 2);
        var row = Assert.Single(Tools(rows));
        row.ToggleDetail!(row, true);
        await Until(() => row.HasDetail);
        row.ToggleDetail!(row, false);
        session.Pin = "someone-else";
        row.ToggleDetail!(row, true);
        Assert.False(row.Expanded);
        Assert.Equal("Bash", row.Text);
        Assert.Equal("Not sent. Tool detail needs your own chat.", vm.Status);
        vm.Selected = null;
    }

    [Fact]
    public async Task ReusedCallIdOffersNoDetailBecauseTheLookupIsAmbiguous()
    {
        using var session = new Session(Snapshot("running"), Call(1), Result(2), Call(3), Result(4), Done);
        var (vm, rows) = await OpenAsync(session, 4);
        Assert.Equal([null, null], Tools(rows).Select(row => row.ToolUseId));
        vm.Selected = null;
    }

    [Fact]
    public async Task RestoredNonTaskChildFoldsResultsIntoExpandableCalls()
    {
        Agent.ContextTurn Use(string id, string body) => new()
        { Role = "assistant", Kind = "tool_use", ToolName = "Bash", ToolUseId = id, ToolArgs = Args, Body = body, Preview = "Bash" };
        using var session = new Session(Done)
        {
            Detail = new("Bash", Args, "ok", false, 0),
            Children = [SubagentRestoreTests.Child("legacy")],
            Turns = [Use("a", $"Bash {Args}"), new() { Role = "user", Kind = "tool_result", ToolUseRef = "a", Body = "ok", Preview = "→ ok" },
                Use("b", $"Bash {Args}\n\nRead {{}}")]
        };
        var (vm, rows) = await OpenAsync(session);
        var tools = Tools(rows);
        Assert.Equal(["Bash · go test ./...", "Bash · go test ./..."], tools.Select(TranscriptPresentation.Describe));
        Assert.All(tools, tool => Assert.Equal("Bash · Running Go tests", TranscriptPresentation.Describe(tool, member: true)));
        Assert.Equal(3, rows.Count);
        Assert.Contains("not shown", rows[2].Text); // the second call in that turn is disclosed
        tools[0].ToggleDetail!(tools[0], true);
        await Until(() => tools[0].HasDetail);
        Assert.Equal(("parent", "legacy", "a"), Assert.Single(session.Reads));
        vm.Selected = null;
    }

    [Theory]
    [InlineData("Read", """{"path":"/work/repo/a/b.go"}""", "a/b.go")]
    [InlineData("Grep", """{"pattern":"foo","path":"/work/repo/src"}""", "in src")]
    [InlineData("RunCommand", """{"cmd":["bash","-lc","a && b"]}""", "bash …")]
    [InlineData("Bash", """{"cmd":["curl","-H","Authorization: Bearer abc123","https://me:pw@x.io"]}""", "curl …")]
    [InlineData("Bash", """{"cmd":["env","API_KEY=abc","x","--password","hunter2"]}""", "env …")]
    [InlineData("custom", """{"n":3,"api_key":"abc","deep":{"x":"hidden"}}""", null)]
    [InlineData("Write", """{"path":"/work/repo/x.txt","content":"cut off he""", "x.txt")]
    [InlineData("RunCommand", """{"cmd":["bash","-lc","cd /x && A=1 go test ./... | tail"]}""", "bash: go test ./... …")]
    [InlineData("Bash", """{"command":"git status"}""", "git status")]
    [InlineData("Bash", """{"cmd":["/usr/bin/git","push","origin"]}""", "git push …")]
    [InlineData("Glob", """{"pattern":"**/*.cs"}""", "**/*.cs")]
    [InlineData("fetch", """{"url":"https://docs.x.io/a?b=c"}""", "https://docs.x.io/…")]
    [InlineData("git_push", """{"remote":"origin","branch":"feature/a-1"}""", "origin feature/a-1")]
    [InlineData("github_issue_close", """{"number":42}""", "#42")]
    [InlineData("ask_user", """{"question":"private"}""", null)]
    [InlineData("Bash", "not json", null)]
    [InlineData("Bash", "{}", null)]
    public void SummaryShowsOnlyAllowlistedValues(string tool, string args, string? expected) =>
        Assert.Equal(expected, ToolInvocation.Summarize(tool, args, "/work/repo"));

    private sealed class Session(params Agent.TaskSubscriptionEvent[] initial) : IAgentSession, ITurnSession, ITaskFeed,
        ISubagentVisibilitySession, ISubagentTranscripts, IChildToolDetails
    {
        private readonly Channel<(Agent.TaskSubscriptionEvent, TaskCompletionSource)> updates =
            Channel.CreateUnbounded<(Agent.TaskSubscriptionEvent, TaskCompletionSource)>();
        public string? Pin = "parent";
        public string? PinnedConversation => Pin;
        public ToolCallDetail? Detail;
        public Agent.SubAgentConversation[] Children = [];
        public Agent.ContextTurn[] Turns = [];
        public List<(string, string, string)> Reads { get; } = [];

        public Task<ToolCallDetail?> ReadChildToolCallAsync(string parent, string child, string toolUseId, CancellationToken token)
        {
            Reads.Add((parent, child, toolUseId));
            return Task.FromResult(Detail);
        }
        public async IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, [EnumeratorCancellation] CancellationToken token)
        {
            foreach (var item in initial) yield return item;
            await foreach (var (item, seen) in updates.Reader.ReadAllAsync(token))
            {
                yield return item;
                seen.SetResult();
            }
        }
        public async Task PublishAsync(Agent.TaskSubscriptionEvent item)
        {
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await updates.Writer.WriteAsync((item, seen));
            await seen.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        public Task<IReadOnlyList<Agent.SubAgentConversation>> ListAsync(string parent, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<Agent.SubAgentConversation>>(Children);
        public Task<IReadOnlyList<Agent.ContextTurn>> ReadChildTurnsAsync(string parent, string child, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<Agent.ContextTurn>>(Turns);
        public Task<bool> DismissAsync(string child, CancellationToken token) => Task.FromResult(true);
        public Task<bool> ReopenAsync(string child, CancellationToken token) => Task.FromResult(true);
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("parent", "Parent", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() => updates.Writer.TryComplete();
    }
}
