using System.Runtime.CompilerServices;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class SlashCommandTests
{
    public static IEnumerable<object[]> EveryCommand()
    {
        foreach (var name in SlashCommands.Names) yield return [name];
        yield return ["nosuchcommand"];
        yield return ["Users/someone/file.txt"];
    }

    [Theory]
    [MemberData(nameof(EveryCommand))]
    public async Task SlashCommandsNeverReachTheModel(string name)
    {
        if (name is "d" or "dev") return; // runs the development launcher helper; Route is asserted below.
        using var session = new Fake();
        var vm = new WorkspaceViewModel();
        var help = 0;
        var chats = 0;
        var quit = 0;
        var model = 0;
        string? find = null;
        string? page = "untouched";
        vm.OpenHelp = () => help++;
        vm.OpenFind = value => find = value;
        vm.OpenSettingsPage = value => page = value;
        vm.OpenChatSearch = () => chats++;
        vm.OpenRename = () => Assert.Fail("rename opens a dialog only with no argument");
        vm.OpenSessionModel = () => model++;
        vm.CloseWindow = () => quit++;
        await vm.LoadAsync(session, "local", default);
        var chatsBefore = vm.Chats.ToArray();
        foreach (var draft in new[]
        {
            $"/{name} dummy-value",
            $"  /{name.ToUpperInvariant()}\tdummy-value",
            $"/{name}\ndummy-value"
        })
        {
            vm.Draft = draft;
            await vm.Send();
            Assert.Equal(0, session.Calls);
            Assert.Equal(0, vm.Transcript.Count);
            Assert.Equal(chatsBefore, vm.Chats);
            Assert.DoesNotContain("dummy-value", vm.Status);
        }
    }

    [Fact]
    public void SlashCommandsRouteDelegatesDAndDevToTheExistingBranches()
    {
        Assert.Equal(SlashAction.Existing, SlashCommands.Route("d").Action);
        Assert.Equal(SlashAction.Existing, SlashCommands.Route("dev").Action);
    }

    [Theory]
    [InlineData("c", "Existing", null)]
    [InlineData("setup", "Existing", null)]
    [InlineData("context", "Existing", null)]
    [InlineData("cloud", "Existing", null)]
    [InlineData("config", "Existing", null)]
    [InlineData("debug", "Existing", null)]
    [InlineData("d", "Existing", null)]
    [InlineData("dev", "Existing", null)]
    [InlineData("help", "Help", null)]
    [InlineData("version", "Help", null)]
    [InlineData("search", "Find", null)]
    [InlineData("s", "Settings", null)]
    [InlineData("settings", "Settings", null)]
    [InlineData("theme", "Settings", "Appearance")]
    [InlineData("color", "Settings", "Appearance")]
    [InlineData("mcp", "Settings", "MCP")]
    [InlineData("runtime", "Settings", "Runtime")]
    [InlineData("m", "Settings", "Local models")]
    // /locus was retired with the locus policy: it is no longer a registered route.
    [InlineData("locus", "Unknown", null)]
    [InlineData("mode", "Settings", "General")]
    [InlineData("strict", "Settings", "General")]
    [InlineData("permissive", "Settings", "General")]
    [InlineData("bypass", "Settings", "General")]
    [InlineData("model", "Model", null)]
    [InlineData("rename", "Rename", null)]
    [InlineData("clear", "NewChat", null)]
    [InlineData("history", "Chats", null)]
    [InlineData("resume", "Chats", null)]
    [InlineData("quit", "Quit", null)]
    [InlineData("exit", "Quit", null)]
    [InlineData("auto", "Unavailable", null)]
    [InlineData("plan", "Plan", null)]
    [InlineData("tools", "Tools", null)]
    [InlineData("tool", "Tool", null)]
    [InlineData("export", "Export", null)]
    [InlineData("traj", "ExportTrajectory", null)]
    [InlineData("restart-agent", "RestartAgent", null)]
    [InlineData("bounce", "RestartAgent", null)]
    [InlineData("context-regen", "ContextMaintenance", null)]
    [InlineData("compact", "ContextMaintenance", null)]
    [InlineData("clear-compacted-context", "ContextMaintenance", null)]
    [InlineData("elide-context", "ContextMaintenance", null)]
    [InlineData("escalate", "Unavailable", null)]
    [InlineData("ultrathink", "Unavailable", null)]
    [InlineData("nosuchcommand", "Unknown", null)]
    [InlineData("Users/someone/file.txt", "Unknown", null)]
    public void RoutesEveryRegistryEntry(string name, string action, string? page)
    {
        var route = SlashCommands.Route(name);
        Assert.Equal(action, route.Action.ToString());
        Assert.Equal(page, route.Page);
    }

    [Fact]
    public void SuggestsEveryNameExactly()
    {
        foreach (var name in SlashCommands.Names) Assert.Equal(name, SlashCommands.Suggest(name));
        Assert.Null(SlashCommands.Suggest("Users/someone/file.txt"));
    }

    [Fact]
    public void SuggestsTheShortestKnownPrefix()
    {
        Assert.Equal("help", SlashCommands.Suggest("he"));
        Assert.Equal("help", SlashCommands.Suggest("hel"));
        Assert.Null(SlashCommands.Suggest("zzz"));
        Assert.Null(SlashCommands.Suggest(""));
        Assert.Null(SlashCommands.Suggest("nosuchcommand"));
    }

    [Fact]
    public void ParseReadsTheFirstWhitespaceToken()
    {
        Assert.Null(SlashCommands.Parse(null));
        Assert.Null(SlashCommands.Parse(""));
        Assert.Null(SlashCommands.Parse("   "));
        Assert.Null(SlashCommands.Parse("hello"));
        Assert.Null(SlashCommands.Parse("hello world"));
        var parsed = SlashCommands.Parse(" /Help  a b ");
        Assert.Equal("help", parsed!.Value.Name);
        Assert.Equal("a b", parsed.Value.Args);
        Assert.Equal(("quit", ""), SlashCommands.Parse("/quit")!.Value);
        Assert.Equal(("quit", ""), SlashCommands.Parse("  /QUIT  ")!.Value);
    }

    [Theory]
    [InlineData("/help", "help")]
    [InlineData("/version", "help")]
    [InlineData("/search what is it", "find:what is it")]
    [InlineData("/settings", "settings:")]
    [InlineData("/theme", "settings:Appearance")]
    [InlineData("/color", "settings:Appearance")]
    [InlineData("/mcp", "settings:MCP")]
    [InlineData("/runtime", "settings:Runtime")]
    [InlineData("/m", "settings:Local models")]
    // /locus is unknown now: the draft is kept with the fixed status and nothing is sent.
    [InlineData("/locus", "unknown:")]
    [InlineData("/mode", "settings:General")]
    [InlineData("/strict", "settings:General")]
    [InlineData("/permissive", "settings:General")]
    [InlineData("/bypass", "settings:General")]
    [InlineData("/history", "chats")]
    [InlineData("/resume", "chats")]
    [InlineData("/quit", "quit")]
    [InlineData("/exit", "quit")]
    public async Task CommandsInvokeExactlyTheirDelegate(string input, string expected)
    {
        using var session = new Fake();
        var vm = new WorkspaceViewModel();
        var help = 0;
        var finds = 0;
        var chats = 0;
        var quit = 0;
        string? find = null;
        string? page = "untouched";
        vm.OpenHelp = () => help++;
        vm.OpenFind = value => { finds++; find = value; };
        vm.OpenSettingsPage = value => page = value;
        vm.OpenChatSearch = () => chats++;
        vm.CloseWindow = () => quit++;
        await vm.LoadAsync(session, "local", default);
        vm.Draft = input;
        await vm.Send();
        var tag = expected.Split(':', 2);
        // The retired /locus keeps its draft with the fixed unknown-command status.
        if (tag[0] == "unknown") Assert.Equal(input, vm.Draft);
        else Assert.Equal("", vm.Draft);
        var others = tag[0] switch
        {
            "help" => finds + chats + quit,
            "find" => help + chats + quit,
            "settings" => help + finds + chats + quit,
            "chats" => help + finds + quit,
            "unknown" => help + finds + chats + quit,
            _ => help + finds + chats
        };
        Assert.Equal(0, others);
        Assert.Equal(0, session.Calls);
        Assert.Equal(0, vm.Transcript.Count);
        switch (tag[0])
        {
            case "help": Assert.Equal(1, help); break;
            case "find":
                Assert.Equal(1, finds);
                Assert.Equal(tag[1], find);
                break;
            case "settings": Assert.Equal(tag[1].Length == 0 ? (string?)null : tag[1], page); break;
            case "chats": Assert.Equal(1, chats); break;
            case "quit": Assert.Equal(1, quit); break;
            case "unknown":
                Assert.Equal("Not sent. Unknown command. Press F1 for Help.", vm.Status);
                Assert.Equal(0, help + finds + chats + quit);
                break;
        }
    }

    [Fact]
    public async Task FindReceivesTheQueryText()
    {
        var vm = new WorkspaceViewModel();
        string? find = null;
        vm.OpenFind = value => find = value;
        await vm.LoadAsync(new Fake(), "local", default);
        vm.Draft = "/search my query";
        await vm.Send();
        Assert.Equal("my query", find);
        Assert.Equal("", vm.Draft);
        vm.Draft = "/search";
        await vm.Send();
        Assert.Equal("", find);
    }

    [Fact]
    public async Task MissingDelegateKeepsTheDraft()
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(new Fake(), "local", default);
        vm.Draft = "/help";
        await vm.Send();
        Assert.Equal("Not sent. That command is not available here.", vm.Status);
        Assert.Equal("/help", vm.Draft);
    }

    [Fact]
    public async Task UnknownCommandsKeepTheDraftAndNeverEchoIt()
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(new Fake(), "local", default);
        vm.Draft = "/zanzibar secret-value";
        await vm.Send();
        Assert.Equal("Not sent. Unknown command. Press F1 for Help.", vm.Status);
        Assert.DoesNotContain("zanzibar", vm.Status);
        Assert.DoesNotContain("secret-value", vm.Status);
        Assert.Equal("/zanzibar secret-value", vm.Draft);
        vm.Draft = "/hel more";
        await vm.Send();
        Assert.Equal("Not sent. Unknown command. Did you mean /help? Press F1 for Help.", vm.Status);
        Assert.Equal("/hel more", vm.Draft);
    }

    [Fact]
    public async Task UnavailableCommandsExplainTheTable()
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(new Fake(), "local", default);
        vm.Draft = "/ultrathink extra";
        await vm.Send();
        Assert.Equal("Not sent. /ultrathink is not available in the desktop yet.", vm.Status);
        Assert.Equal(0, vm.Transcript.Count);
    }

    [Fact]
    public async Task ContextMaintenanceRequiresAnOwnIdleChat()
    {
        using var session = new Fake();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        var opened = 0;
        string? name = null;
        vm.OpenContextAction = value => { opened++; name = value; };
        foreach (var draft in new[] { "/context-regen x", "/compact", "/clear-compacted-context", "/elide-context" })
        {
            vm.Draft = draft;
            await vm.Send();
            Assert.Equal("Not sent. Context maintenance needs your own idle chat.", vm.Status);
            Assert.Equal(draft, vm.Draft);
            Assert.Equal(0, session.Calls);
            Assert.Equal(0, vm.Transcript.Count);
        }
        Assert.Equal(0, opened);
        Assert.Null(name);
    }

    [Fact]
    public async Task ContextMaintenanceInvokesTheDelegateOnceInAnOwnIdleChat()
    {
        using var session = new ModelFake { PinnedConversation = "mine", Listed = true };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        var opened = 0;
        string? name = null;
        vm.OpenContextAction = value => { opened++; name = value; };
        vm.Draft = "/compact";
        await vm.Send();
        Assert.Equal(1, opened);
        Assert.Equal("compact", name);
        Assert.Equal("", vm.Draft);
        Assert.Equal(0, session.Calls);
        Assert.Equal(0, vm.Transcript.Count);
    }

    [Fact]
    public async Task ContextMaintenanceKeepsTheDraftWithoutADelegate()
    {
        using var session = new ModelFake { PinnedConversation = "mine", Listed = true };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        vm.Draft = "/elide-context";
        await vm.Send();
        Assert.Equal("Not sent. That command is not available here.", vm.Status);
        Assert.Equal("/elide-context", vm.Draft);
    }

    [Fact]
    public async Task ModelCommandRequiresAnOwnIdleChat()
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(new Fake(), "local", default);
        var opened = 0;
        vm.OpenSessionModel = () => opened++;
        vm.Draft = "/model gpt-x";
        await vm.Send();
        Assert.Equal("Not sent. The chat model can be changed only in your own chat after its messages load.", vm.Status);
        Assert.Equal("/model gpt-x", vm.Draft);
        Assert.Equal(0, opened);
    }

    [Fact]
    public async Task ModelCommandOpensThePickerInAnOwnIdleChat()
    {
        using var session = new ModelFake { PinnedConversation = "mine", Listed = true };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        Assert.True(vm.CanPickSessionModel);
        var opened = 0;
        vm.OpenSessionModel = () => opened++;
        vm.Draft = "/model";
        await vm.Send();
        Assert.Equal(1, opened);
        Assert.Equal("", vm.Draft);
    }

    [Fact]
    public async Task RenameRequiresASelectedChat()
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(new Fake(), "local", default);
        vm.Draft = "/rename Better title";
        await vm.Send();
        Assert.Equal("Not sent. Open a chat before you rename it.", vm.Status);
        Assert.Equal("/rename Better title", vm.Draft);
    }

    [Fact]
    public async Task RenameWithNoArgumentOpensTheDialog()
    {
        using var session = new ModelFake { PinnedConversation = "mine", Listed = true };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        var opened = 0;
        vm.OpenRename = () => opened++;
        vm.Draft = "/rename";
        await vm.Send();
        Assert.Equal(1, opened);
        Assert.Equal("", vm.Draft);
        Assert.Equal(0, session.Renames);
    }

    [Fact]
    public async Task RenameAppliesTheTitleOnce()
    {
        using var session = new ModelFake { PinnedConversation = "mine", Listed = true };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        vm.Draft = "/rename Better title";
        await vm.Send();
        Assert.Equal(1, session.Renames);
        Assert.Equal("", vm.Draft);
        Assert.Contains(vm.Chats, chat => chat.Title == "Better title");
    }

    [Fact]
    public async Task FailedRenameKeepsTheStatusAndDraft()
    {
        using var session = new ModelFake { PinnedConversation = "mine", Listed = true, RenameResult = false };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        vm.Draft = "/rename Better title";
        await vm.Send();
        Assert.Equal("Could not confirm the chat rename.", vm.Status);
        Assert.Equal("/rename Better title", vm.Draft);
    }

    [Fact]
    public async Task ClearStartsANewChatWithoutAddingOne()
    {
        using var session = new Fake();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        var before = vm.Chats.ToArray();
        vm.Draft = "/clear";
        await vm.Send();
        Assert.Equal("", vm.Draft);
        Assert.Equal(0, session.Calls);
        Assert.Equal(before, vm.Chats);
        Assert.Null(vm.Selected);
        Assert.Equal(0, vm.Transcript.Count);
    }

    [Fact]
    public async Task CommandsAreRejectedWithAttachments()
    {
        using var session = new Fake();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        var marker = vm.RegisterImages([new SavedBlock("", "image/png", [1, 2, 3])]);
        Assert.NotNull(marker);
        vm.Draft = marker;
        Assert.True(vm.HasThumbnails);
        var help = 0;
        vm.OpenHelp = () => help++;
        vm.Draft = "/help " + marker;
        await vm.Send();
        Assert.Equal("Not sent. Commands cannot have attachments.", vm.Status);
        Assert.Equal("/help " + marker, vm.Draft);
        Assert.Equal(0, help);
        Assert.Equal(0, session.Calls);
    }

    [Theory]
    [InlineData("/C")]
    [InlineData("/C secret-value")]
    [InlineData("/context extra")]
    [InlineData("/SETUP x")]
    [InlineData("/D")]
    [InlineData("/D x")]
    [InlineData("/DEV path")]
    [InlineData("/")]
    public async Task VariantsAreNeverSentOrEchoed(string input)
    {
        using var session = new Fake();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        vm.Draft = input;
        await vm.Send();
        Assert.Equal(0, session.Calls);
        Assert.Equal(0, vm.Transcript.Count);
        Assert.Empty(vm.Chats);
        Assert.Null(vm.Selected);
        Assert.DoesNotContain("secret-value", vm.Status);
        Assert.DoesNotContain("path", vm.Status);
    }

    [Fact]
    public async Task PlainMessagesStillSend()
    {
        using var session = new Fake();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        vm.Draft = "hello";
        var send = vm.Send();
        session.End.TrySetResult();
        await send;
        Assert.Equal(1, session.Calls);
        Assert.Single(vm.Chats);
    }

    [Fact]
    public async Task PinnedSessionsRefuseRestartBeforeAnyRpc()
    {
        using var session = new RestartFake { Pinned = true };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        foreach (var draft in new[] { "/restart-agent rebuild", "/bounce" })
        {
            vm.Draft = draft;
            await vm.Send();
            Assert.Equal("Restart unavailable: generation-aware restart is not implemented. The exact host must remain running; runtime changes requiring shutdown were not saved.", vm.Status);
            Assert.Equal(0, session.Requests);
        }
        Assert.Equal(0, session.Calls);
        Assert.Equal(0, vm.Transcript.Count);
    }

    [Fact]
    public async Task ViewerSessionsRefuseRestartBeforeAnyRpc()
    {
        using var session = new RestartFake { ViewerRefusal = true };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        vm.Draft = "/restart-agent rebuild";
        await vm.Send();
        Assert.Equal("Read-only viewer.", vm.Status);
        Assert.Equal(0, session.Requests);
        Assert.Equal(0, session.Calls);
        Assert.Equal(0, vm.Transcript.Count);
    }

    [Theory]
    [InlineData("/restart-agent rebuild the agent", "rebuild the agent")]
    [InlineData("/bounce  clear the state ", "clear the state")]
    [InlineData("/restart-agent", "user-requested restart")]
    [InlineData("/bounce", "user-requested restart")]
    public async Task RestartSendsTheReasonOnce(string input, string expected)
    {
        using var session = new RestartFake();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        vm.Draft = input;
        await vm.Send();
        Assert.Equal("", vm.Draft);
        Assert.Equal(expected, Assert.Single(session.Reasons));
        Assert.Equal(1, session.Requests);
        Assert.Equal(0, session.Calls);
        Assert.Equal(0, vm.Transcript.Count);
    }

    [Fact]
    public async Task RestartCompletionKeepsTheLocalCommandBehavior()
    {
        using var session = new RestartFake { Outcome = RestartAgentOutcome.Succeeded };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        vm.Draft = "/restart-agent";
        await vm.Send();
        Assert.Equal("shutdown complete; the agent restarts when you reopen the app.", vm.Status);
        Assert.Equal(0, session.Calls);
        Assert.Equal(0, vm.Transcript.Count);
        Assert.Null(vm.Selected);
        Assert.DoesNotContain(vm.Chats, chat => chat.Title.Contains("restart"));
    }

    [Fact]
    public async Task RestartOutOfBudgetSurfacesTheFixedIncompleteStatus()
    {
        using var session = new RestartFake { Outcome = RestartAgentOutcome.Incomplete };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        vm.Draft = "/bounce";
        await vm.Send();
        Assert.Equal("shutdown accepted but incomplete; automatic replacement blocked.", vm.Status);
        Assert.Equal(1, session.Requests);
        Assert.Equal(0, vm.Transcript.Count);
    }

    [Fact]
    public async Task UnroutedRestartNeedsAConnectedRestartSession()
    {
        // A session that does not offer the restart service keeps the draft.
        using var session = new Fake();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        vm.Draft = "/restart-agent secret-value";
        await vm.Send();
        Assert.Equal("Not sent. Restart needs a connected agent session.", vm.Status);
        Assert.Equal("/restart-agent secret-value", vm.Draft);
        Assert.DoesNotContain("secret-value", vm.Status);
        Assert.Equal(0, session.Calls);
        Assert.Equal(0, vm.Transcript.Count);
    }

    private class RestartFake : Fake, IRestartAgentSession
    {
        public bool Pinned { get; init; }
        public RestartAgentOutcome Outcome { get; init; } = RestartAgentOutcome.Rejected;
        public bool ViewerRefusal { get; init; }
        public List<string> Reasons { get; } = [];

        public int Requests
        {
            get => Reasons.Count;
        }

        public Task<RestartAgentOutcome> RestartAgentAsync(string reason, CancellationToken token)
        {
            if (ViewerRefusal) throw new InvalidOperationException("Read-only viewer.");
            Reasons.Add(reason);
            return Task.FromResult(Outcome);
        }
    }

    private class Fake : IAgentSession, IWorkspaceTurnSession, IChatRecapSession
    {
        public TaskCompletionSource End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        public string? PinnedConversation { get; init; }
        public bool Listed { get; init; }

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            Calls++;
            yield return new() { TokenDelta = new() { Content = "partial" } };
            await End.Task.WaitAsync(token); // EOF without a final response is ambiguous.
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, CancellationToken token) => SendAsync(id, text, token);

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, string devWorkDir, CancellationToken token) =>
            SendAsync(id, text, token);

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(PinnedConversation == null ? [] : Listed
                ? [new("mine", "Own", "", ""), new("other", "Other", "", "")]
                : [new("other", "Other", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public Task<string?> ReadRecapAsync(string id, CancellationToken token) => Task.FromResult<string?>("Recap");
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class ModelFake : Fake, ISessionModelSession, IChatRenameSession
    {
        public int Renames { get; private set; }
        public bool RenameResult { get; init; } = true;

        public Task<bool> RenameAsync(string id, string title, CancellationToken token)
        {
            Renames++;
            return Task.FromResult(RenameResult);
        }

        public Task<SessionModelOffer> ReadSessionModelAsync(string id, string workDir, CancellationToken token) =>
            throw new NotSupportedException();
    }
}
