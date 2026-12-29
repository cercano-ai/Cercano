using Google.Protobuf;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class WorkspaceTurnTests
{
    [Theory]
    [InlineData("/debug task add id pending dummy-value")]
    [InlineData("/cloud key work dummy-value")]
    [InlineData("/config cloud-api-key dummy-value")]
    [InlineData("  /CONFIG\tcloud_api_key dummy-value")]
    public async Task LocalCommandsNeverBecomeMessages(string input)
    {
        using var session = new Controlled();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        vm.Draft = input;
        var send = vm.Send();
        session.End.TrySetResult();
        await send;
        Assert.Equal(0, session.Calls);
        Assert.Equal(0, vm.Transcript.Count);
        Assert.Null(vm.Selected);
        Assert.Empty(vm.Chats);
        Assert.DoesNotContain("dummy-value", vm.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SwitchingKeepsTurnAndOnlyExplicitStopCancels(bool stop)
    {
        using var session = new Controlled();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        vm.Draft = "one";
        var pending = vm.Send();
        var chat = Assert.Single(vm.Chats);
        Assert.True(vm.CanStop);
        vm.Draft = "two";
        await vm.Send();
        Assert.Equal(1, session.Calls);
        vm.NewChat();
        vm.Stop();
        Assert.False(session.Token.IsCancellationRequested);
        vm.Selected = chat;
        Assert.Equal("two", vm.Draft);
        Assert.Equal("partial", vm.Transcript[1].Text);
        if (stop) vm.Stop();
        else session.End.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(stop, session.Token.IsCancellationRequested);
        Assert.Equal(0, session.RecapReads);
        Assert.False(vm.CanStop);
        Assert.False(vm.CanSend);
        Assert.Equal(TranscriptKind.Warning, vm.Transcript[2].Kind);
        Assert.True(vm.CanCheckHistory);
        var partial = vm.Transcript;
        session.Fail = true;
        await vm.CheckHistory();
        Assert.Same(partial, vm.Transcript);
        Assert.False(vm.CanSend);
        session.Fail = false;
        await vm.CheckHistory();
        Assert.NotSame(partial, vm.Transcript);
        Assert.False(vm.CanCheckHistory);
        Assert.Equal("two", vm.Draft);
        Assert.True(vm.CanSend);
        Assert.Equal(1, session.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyHydratedOwnerCanSend(bool listed)
    {
        using var session = new Controlled { PinnedConversation = "mine", Listed = listed };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        Assert.Equal("mine", vm.Selected?.Id);
        vm.Draft = "draft";
        Assert.True(vm.CanSend);
        vm.Selected = vm.Chats.Single(c => c.Id == "other");
        await vm.HistoryLoaded;
        vm.Draft = "not sent";
        await vm.Send();
        Assert.Equal(0, session.Calls);
        session.Fail = true;
        vm.NewChat();
        await vm.HistoryLoaded;
        Assert.Equal("draft", vm.Draft);
        Assert.False(vm.CanSend);
    }

    [Fact]
    public async Task SidebarOpensOnlyExplicitlyAndPreservesDraftDuringSearch()
    {
        using var session = new Controlled { PinnedConversation = "mine", Listed = true, ListedActivity = DateTimeOffset.UtcNow };
        var vm = new WorkspaceViewModel();
        var path = Path.GetTempFileName();
        try
        {
            var prefs = new ChatNavigation(path);
            await vm.ConfigureNavigationAsync("first", prefs);
            await vm.LoadAsync(session, "local", default);
            await vm.HistoryLoaded;
            Assert.DoesNotContain(vm.Sidebar, r => r.Label == "RECENTS");
            vm.Sidebar.Single(r => r.Label == "Other").Open();
            await vm.HistoryLoaded;
            Assert.Equal("Other", vm.Sidebar.Last().Label);
            Assert.Equal(2, vm.Sidebar.Count(r => r.Label == "Other"));
            vm.Draft = "keep";
            vm.Query = "Own";
            Assert.DoesNotContain(vm.Sidebar, r => r.Label is "RECENTS" or "Other");
            Assert.Equal("keep", vm.Draft);
            vm.Query = "";
            vm.Sidebar.Last().TogglePin();
            Assert.Equal("PINNED", vm.Sidebar.First().Label);
            Assert.Single(vm.Sidebar, r => r.Label == "Other");
            await vm.ConfigureNavigationAsync("second", prefs);
            Assert.DoesNotContain(vm.Sidebar, r => r.Pinned);
            await vm.ConfigureNavigationAsync("first", new ChatNavigation(path));
            Assert.Single(vm.Sidebar, r => r.Pinned);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true, 0)]
    [InlineData(true, false, 31)]
    public async Task DecisionsAreBoundToTheVisibleOwnerPrompt(bool supported, bool allow, int length = 32)
    {
        var proof = ByteString.CopyFrom(System.Security.Cryptography.RandomNumberGenerator.GetBytes(length));
        using var session = new Controlled { Prompt = new()
        {
            ToolName = "Write", ToolUseId = "tool", InputRequestId = "unique",
            DecisionProof = proof, SupportsExactDecision = supported, ArgsJson = "sensitive", Disclosure = "exact invocation"
        }};
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        vm.Draft = "one";
        var send = vm.Send();
        var chat = Assert.Single(vm.Chats);
        if (supported && length == 32)
        {
            var shown = Assert.IsType<ToolPrompt>(vm.CurrentPrompt);
            Assert.DoesNotContain(proof.ToBase64(), shown.Details);
            session.Prompt.DecisionProof = ByteString.Empty;
            Assert.Contains("exact invocation", shown.Details);
            vm.NewChat();
            await shown.AllowOnce();
            Assert.Empty(session.Decisions);
            Assert.True(vm.HasHiddenApproval);
            vm.ReviewApproval();
            Assert.False(vm.HasHiddenApproval);
            Assert.Equal(chat, vm.Selected);
            await (allow ? shown.AllowOnce() : shown.Deny());
            await shown.AllowOnce();
            Assert.Equal((chat.Id, "tool", "unique", allow, proof), Assert.Single(session.Decisions));
        }
        else Assert.Empty(session.Decisions);
        Assert.Null(vm.CurrentPrompt);
        session.End.SetResult();
        await send;
        for (var i = 0; i < vm.Transcript.Count; i++) Assert.DoesNotContain("sensitive", vm.Transcript[i].Text);
    }

    [Theory]
    [InlineData("/d")]
    [InlineData("/dev")]
    public async Task DevelopmentUsesCliRepositoryAndPrompt(string command)
    {
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "dev test " + Guid.NewGuid()));
        try
        {
            using var session = new Controlled();
            var vm = new WorkspaceViewModel();
            await vm.LoadAsync(session, "test", CancellationToken.None);
            vm.Draft = command + " " + root.FullName;
            await vm.Send();
            Assert.Equal(0, session.Calls);
            Assert.NotEmpty(vm.Draft);
            root.CreateSubdirectory("source/server/cmd/cercano");
            var cli = root.CreateSubdirectory("source/clients/cli");
            File.WriteAllText(Path.Combine(cli.FullName, "main.go"), "");
            session.End.SetResult();
            await vm.Send();
            Assert.Equal(1, session.Calls);
            Assert.Equal(root.FullName, session.Repo);
            Assert.Equal("DEV · " + root.FullName, vm.WorkingFolder);
            Assert.StartsWith("You are now in Cercano development mode", vm.Transcript[0].Text);
            Assert.Contains(root.FullName, vm.Transcript[0].Text);
            vm.NewChat();
            Assert.Empty(vm.Transcript.DevWorkDir);
            Assert.Equal("Folder · " + Environment.CurrentDirectory, vm.WorkingFolder);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("acquisition")]
    [InlineData("validation")]
    [InlineData("adoption")]
    public async Task NewChatEmitsFixedDiagnostics(string? failedStage)
    {
        var root = Directory.CreateTempSubdirectory("new-chat-diagnostics-");
        var diagnostics = new InteractionDiagnostics(() => root.FullName);
        using var first = new Controlled { PinnedConversation = "mine", Listed = true };
        using var next = new Controlled { PinnedConversation = failedStage == "validation" ? "mine" : "synthetic-new-id" };
        var acquired = new TaskCompletionSource<IAgentSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var vm = new WorkspaceViewModel
            {
                Diagnostics = diagnostics,
                AcquireChat = _ => acquired.Task,
                AdoptChat = _ =>
                {
                    if (failedStage == "adoption") throw new IOException("synthetic-adoption-detail");
                }
            };
            await vm.LoadAsync(first, "synthetic-endpoint", default);
            await vm.HistoryLoaded;
            var opening = vm.StartChat();
            var blocked = vm.StartChat();
            if (failedStage == "acquisition") acquired.SetException(new IOException("synthetic-acquisition-detail"));
            else acquired.SetResult(next);
            Assert.False(await blocked);
            Assert.Equal(failedStage == null, await opening);
            await vm.HistoryLoaded;
            Assert.Equal(failedStage == null ? next.PinnedConversation : first.PinnedConversation, vm.Selected?.Id);

            // The same sidebar action returns to the owned chat from a browsed chat.
            vm.Selected = vm.Chats.Single(c => c.Id == "other");
            await vm.HistoryLoaded;
            Assert.False(await vm.StartChat());
            await vm.HistoryLoaded;
            await diagnostics.CompleteAsync().WaitAsync(TimeSpan.FromSeconds(5));

            var file = Path.Combine(root.FullName, "Cercano", "Diagnostics", InteractionDiagnostics.FileName);
            var actual = new List<string>();
            foreach (var line in await File.ReadAllLinesAsync(file))
            {
                using var json = JsonDocument.Parse(line);
                var item = json.RootElement;
                var code = item.GetProperty("event").GetString()!;
                if (!code.StartsWith("newChat", StringComparison.Ordinal)) continue;
                Assert.All(item.EnumerateObject(), field => Assert.Contains(field.Name, new[] { "utc", "event", "outcome" }));
                actual.Add(item.TryGetProperty("outcome", out var outcome) ? $"{code}:{outcome.GetString()}" : code);
            }
            string[] expected = failedStage switch
            {
                "acquisition" or "validation" => ["newChatStart", "newChatBlocked", "newChatAcquisition:failed"],
                "adoption" => ["newChatStart", "newChatBlocked", "newChatAcquisition:succeeded", "newChatAdoption:failed"],
                _ => ["newChatStart", "newChatBlocked", "newChatAcquisition:succeeded", "newChatAdoption:succeeded"]
            };
            Assert.Equal(expected, actual);
        }
        finally
        {
            await diagnostics.CompleteAsync().WaitAsync(TimeSpan.FromSeconds(5));
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FreshOwnerIsAdoptedOnlyAfterSuccess()
    {
        using var first = new Controlled { PinnedConversation = "mine", Listed = true };
        using var next = new Controlled { PinnedConversation = "new" };
        IAgentSession current = first;
        var vm = new WorkspaceViewModel { AdoptChat = value => current = value,
            AcquireChat = _ => throw new IOException() };
        await vm.LoadAsync(first, "test", default);
        await vm.HistoryLoaded;
        vm.Draft = "keep";
        await vm.StartChat();
        Assert.Same(first, current);
        Assert.Equal("keep", vm.Draft);
        var acquired = new TaskCompletionSource<IAgentSession>();
        int calls = 0;
        vm.AcquireChat = _ => { calls++; return acquired.Task; };
        var opening = vm.StartChat();
        await vm.StartChat();
        Assert.Equal(1, calls);
        Assert.False(vm.CanSend);
        acquired.SetResult(next);
        await opening;
        await vm.HistoryLoaded;
        Assert.Same(next, current);
        Assert.Equal("new", vm.Selected?.Id);
        Assert.Empty(vm.Draft);
        vm.Selected = vm.Chats.Single(c => c.Id == "mine");
        await vm.HistoryLoaded;
        Assert.Equal("keep", vm.Draft);
        Assert.True(vm.CanSend);
        Assert.Same(first, current);
        // An acquisition returning the already-retained second transport is rejected.
        Assert.False(await vm.StartChat());
        Assert.Equal("mine", vm.Selected?.Id);
        Assert.Same(first, current);
        Assert.Same(next, Assert.Single(vm.RetainedSessions));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ResumeRequiresExplicitActionAndVerifiedOwner()
    {
        using var first = new Controlled { PinnedConversation = "mine", Listed = true };
        using var next = new Controlled { PinnedConversation = "other" };
        IAgentSession current = first;
        int requests = 0;
        var result = new TaskCompletionSource<IAgentSession>();
        var vm = new WorkspaceViewModel { AdoptChat = s => current = s,
            ResumeOwner = (id, _) => { Assert.Equal("other", id); requests++; return result.Task; } };
        await vm.LoadAsync(first, "test", default);
        await vm.HistoryLoaded;
        vm.Selected = vm.Chats.Single(c => c.Id == "other");
        await vm.HistoryLoaded;
        vm.Draft = "keep";
        var before = vm.Transcript;
        Assert.Equal(0, requests);
        Assert.False(vm.CanSend);
        var pending = vm.ResumeChat();
        await vm.ResumeChat();
        Assert.Equal(1, requests);
        result.SetCanceled();
        await pending;
        Assert.Same(first, current);
        Assert.Same(before, vm.Transcript);
        Assert.True(vm.CanResumeChat);
        result = new();
        result.SetResult(next);
        await vm.ResumeChat();
        await vm.HistoryLoaded;
        Assert.Same(next, current);
        Assert.Equal(2, requests);
        Assert.Equal("keep", vm.Draft);
        Assert.True(vm.CanSend);
        Assert.False(vm.CanResumeChat);
        Assert.Equal(2, vm.Chats.Count());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateReopensExactChatEvenBeforeFirstMessage(bool listed)
    {
        using var first = new Controlled { PinnedConversation = "temp", Listed = listed };
        using var next = new Controlled { PinnedConversation = "other" };
        IAgentSession current = first;
        var vm = new WorkspaceViewModel { AdoptChat = s => current = s,
            ResumeOwner = (id, _) => { Assert.Equal("other", id); return Task.FromResult<IAgentSession>(next); } };
        await vm.LoadAsync(first, "test", default);
        await vm.RestoreUpdatedChatAsync("other");
        await vm.HistoryLoaded;
        Assert.Same(next, current);
        Assert.Equal("other", vm.Selected?.Id);
        Assert.Single(vm.Chats, c => c.Id == "other");
        Assert.Equal(0, first.Calls + next.Calls);
    }

    [Fact]
    public async Task InputAttentionNotifiesWhenOneOfTwoLiveApprovalsClears()
    {
        using var session = new Controlled { Prompt = new()
        {
            ToolName = "Write", ToolUseId = "tool", InputRequestId = "approval",
            DecisionProof = ByteString.CopyFrom(new byte[32]), SupportsExactDecision = true
        }};
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "fixture", default);
        var notifications = new List<bool>();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(WorkspaceViewModel.HasPendingInput)) notifications.Add(vm.HasPendingInput); };
        vm.Draft = "first";
        var first = vm.Send();
        var firstChat = vm.Selected!;
        vm.NewChat();
        vm.Draft = "second";
        var second = vm.Send();
        var secondChat = vm.Selected!;
        Assert.True(vm.NeedsInput(firstChat.Id));
        Assert.True(vm.NeedsInput(secondChat.Id));
        await vm.CurrentPrompt!.Deny();
        Assert.True(vm.NeedsInput(firstChat.Id));
        Assert.False(vm.NeedsInput(secondChat.Id));
        Assert.Equal(new[] { true, true, true }, notifications);
        session.End.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(vm.HasPendingInput);
        Assert.Equal(new[] { true, true, true, false }, notifications);
    }

    private sealed class Controlled : IAgentSession, IWorkspaceTurnSession, IPromptSession, IChatRecapSession
    {
        public int RecapReads { get; private set; }
        public Task<string?> ReadRecapAsync(string id, CancellationToken token)
        {
            RecapReads++;
            return Task.FromResult<string?>("Recap");
        }

        public TaskCompletionSource End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Agent.PermissionRequired? Prompt { get; init; }
        public List<(string, string, string, bool, ByteString)> Decisions { get; } = [];
        public Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow, ByteString proof, CancellationToken token)
        {
            Decisions.Add((chat, tool, prompt, allow, proof));
            return Task.FromResult(true);
        }
        public string? Repo { get; private set; }
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, string devWorkDir, CancellationToken token)
        {
            Repo = devWorkDir;
            return SendAsync(id, text, token);
        }
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, CancellationToken token) => SendAsync(id, text, token);
        public int Calls { get; private set; }
        public CancellationToken Token { get; private set; }
        public string? PinnedConversation { get; init; }
        public bool Listed { get; init; }
        public bool Fail { get; set; }
        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            Calls++;
            Token = token;
            yield return new() { TokenDelta = new() { Content = "partial" } };
            if (Prompt != null) yield return new() { PermissionRequired = Prompt };
            await End.Task.WaitAsync(token); // EOF without a final response is ambiguous.
        }
        public DateTimeOffset? ListedActivity { get; init; }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>(
            PinnedConversation == null ? [] : Listed ? [new("mine", "Own", "", "", ListedActivity), new("other", "Other", "", "", ListedActivity)] : [new("other", "Other", "", "")]);
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            if (Fail) throw new IOException();
            yield break;
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
