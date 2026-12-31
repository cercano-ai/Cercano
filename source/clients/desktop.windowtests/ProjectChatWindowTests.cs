using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Runtime.CompilerServices;
using Grpc.Core;
using Wire = global::Agent;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Phase 3 item 3 in the real window: "New chat in project…" from a project header's keyboard
// menu. The starting folder is prefilled from the project default and can be overridden; blank
// or relative folders are refused (never defaulted); the created row is opened by normal
// selection and the first Send resumes exactly that chat. Synthetic chats, an in-memory store
// and an isolated HOME only; no agent, account or user data is touched.
public sealed class ProjectChatWindowTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [AvaloniaFact]
    public async Task OverrideFolderOpensTheCreatedChatAndFirstSendResumesIt()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model, store) = (f.Window, f.Model, f.Store);
        model.NewConversationId = () => "made1";

        var dialog = await OpenNewChatAsync(f, "Alpha");
        var dir = Folder(dialog);
        Assert.Equal("/work/alpha", dir.Text); // prefilled from the project's default directory
        dir.Text = "/work/override";
        Settle(dialog);
        Press(dialog, PhysicalKey.Enter);
        await WaitAsync(window, () => model.Selected?.Id == "made1" && !window.OwnedWindows.Any(w => w.IsVisible));

        var request = Assert.Single(store.Creates);
        Assert.Equal(("p-alpha", "made1", "/work/override"), (request.ProjectId, request.ConversationId, request.WorkDir));
        Assert.Equal("/work/override", store.ChatDirs["made1"]);
        Assert.Equal("/work/override", model.Chats.Single(c => c.Id == "made1").Project);
        Assert.Equal("p-alpha", model.Projects.ProjectOf("made1"));
        Assert.Equal("/work/alpha", model.Projects.Projects.Single(p => p.Id == "p-alpha").DefaultDir); // default unchanged
        Assert.Equal("/work/mine", model.Chats.Single(c => c.Id == "mine").Project); // existing chat untouched
        Assert.Empty(f.Acquired); // never the plain New chat path: no second chat
        Assert.Empty(f.Resumed);  // opening is selection only

        // First Send resumes the created id (normal activation) and sends there, in its folder.
        model.Draft = "hello project";
        await model.Submit();
        await WaitAsync(window, () => f.Sends.Count == 1 && !model.ChangingChat);
        Assert.Equal(["made1"], f.Resumed);
        Assert.Equal(("made1", "hello project"), f.Sends[0]);
        Assert.Equal("made1", model.Selected?.Id);
        Assert.Equal(["made1"], store.ChatDirs.Keys.Where(k => k.StartsWith("made")).ToArray());
    }

    [AvaloniaFact]
    public async Task CancelCreatesNothing()
    {
        await using var f = await Fixture.StartAsync();
        var dialog = await OpenNewChatAsync(f, "Alpha");
        Folder(dialog).Text = "/work/other";
        Settle(dialog);
        Press(dialog, PhysicalKey.Escape);
        await WaitAsync(f.Window, () => !f.Window.OwnedWindows.Any(w => w.IsVisible));
        Assert.Empty(f.Store.Creates);
        Assert.Equal("mine", f.Model.Selected?.Id);
        Assert.Equal(["mine"], f.Model.Chats.Select(c => c.Id).ToArray());
    }

    [AvaloniaFact]
    public async Task BlankOrRelativeFolderIsRefusedWithoutFallback()
    {
        await using var f = await Fixture.StartAsync();
        // Clearing the offered folder leaves it blank and Create stays disabled.
        var dialog = await OpenNewChatAsync(f, "Empty");
        var dir = Folder(dialog);
        dir.Text = "";
        Settle(dialog);
        Assert.Equal("", dir.Text ?? "");
        Assert.False(Primary(dialog).IsEnabled);
        dir.Text = "relative/path";
        Settle(dialog);
        Assert.False(Primary(dialog).IsEnabled);
        Press(dialog, PhysicalKey.Enter);
        Settle(f.Window);
        Assert.True(dialog.IsVisible);
        Press(dialog, PhysicalKey.Escape);
        await WaitAsync(f.Window, () => !f.Window.OwnedWindows.Any(w => w.IsVisible));

        // The model refuses the same inputs directly; it never substitutes the project default.
        Assert.Equal(ProjectOutcome.Unavailable, (await f.Model.NewChatInProjectAsync("p-alpha", "")).Outcome);
        Assert.Equal(ProjectOutcome.Unavailable, (await f.Model.NewChatInProjectAsync("p-alpha", "  ")).Outcome);
        Assert.Equal(ProjectOutcome.Unavailable, (await f.Model.NewChatInProjectAsync("p-alpha", "rel")).Outcome);
        Assert.Equal(WorkspaceViewModel.ProjectChatFolderRequired, f.Model.Status);
        Assert.Empty(f.Store.Creates);
        Assert.Equal("mine", f.Model.Selected?.Id);
    }

    [AvaloniaFact]
    public async Task NoDefaultProjectOffersOrdinaryNewChatFolderVisiblyAndEditably()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model, store) = (f.Window, f.Model, f.Store);
        model.NewConversationId = () => "made1";
        // The same source an ordinary New chat's first Send uses for its folder.
        var ordinary = AgentSession.ResolveFolder("").Folder;
        Assert.True(Directory.Exists(ordinary));

        var dialog = await OpenNewChatAsync(f, "Empty");
        var dir = Folder(dialog);
        Assert.Equal(ordinary, dir.Text);
        Assert.False(dir.IsReadOnly);
        Assert.True(dir.IsEffectivelyVisible);
        Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == MainWindow.ProjectChatOrdinaryFolderNote);
        Assert.True(Primary(dialog).IsEnabled); // no typing needed

        // Editing to an invalid path disables Create; nothing silently replaces it.
        dir.Text = "relative/path";
        Settle(dialog);
        Assert.False(Primary(dialog).IsEnabled);
        Press(dialog, PhysicalKey.Enter);
        Settle(window);
        Assert.True(dialog.IsVisible);
        Assert.Empty(store.Creates);
        Assert.Equal("relative/path", dir.Text);

        dir.Text = ordinary;
        Settle(dialog);
        Press(dialog, PhysicalKey.Enter);
        await WaitAsync(window, () => model.Selected?.Id == "made1" && !window.OwnedWindows.Any(w => w.IsVisible));
        var request = Assert.Single(store.Creates);
        Assert.Equal(("p-empty", "made1", ordinary), (request.ProjectId, request.ConversationId, request.WorkDir));
        Assert.Equal("", model.Projects.Projects.Single(p => p.Id == "p-empty").DefaultDir); // default not set
        Assert.Empty(f.Acquired);
    }

    [AvaloniaFact]
    public void OrdinaryFolderIsOfferedOnlyWhenSafe()
    {
        using var home = new HomeScope();
        var existing = home.Folder.FullName;
        Assert.Equal(existing, WorkspaceViewModel.SafeNewChatFolder(existing));
        Assert.Equal("", WorkspaceViewModel.SafeNewChatFolder(Path.Combine(existing, "missing")));
        Assert.Equal("", WorkspaceViewModel.SafeNewChatFolder(Path.GetPathRoot(existing)));
        Assert.Equal("", WorkspaceViewModel.SafeNewChatFolder("relative"));
        Assert.Equal("", WorkspaceViewModel.SafeNewChatFolder(""));
        Assert.Equal("", WorkspaceViewModel.SafeNewChatFolder(null));
        Assert.Equal("", WorkspaceViewModel.SafeNewChatFolder(existing + "\0x"));
    }

    [AvaloniaFact]
    public async Task LostAnswerRetryResendsTheSameChatAndFolder()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model, store) = (f.Window, f.Model, f.Store);
        var ids = 0;
        model.NewConversationId = () => "made" + ++ids;
        store.DropNextAnswers = 1;

        var dialog = await OpenNewChatAsync(f, "Alpha");
        var dir = Folder(dialog);
        dir.Text = "/work/retry";
        Settle(dialog);
        Press(dialog, PhysicalKey.Enter);
        await WaitAsync(window, () => store.Creates.Count == 1 && !model.ChangingProjects);
        Assert.True(dialog.IsVisible); // unconfirmed: stays open with feedback
        Assert.True(dir.IsReadOnly);   // folder locked to the pending request
        Assert.Equal("mine", model.Selected?.Id);
        Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == WorkspaceViewModel.ProjectsUnconfirmed);
        Assert.True(model.HasPendingProjectRetry);

        // A different folder cannot be sent while the first request is unconfirmed.
        Assert.Equal(ProjectOutcome.Unconfirmed, (await model.NewChatInProjectAsync("p-alpha", "/work/other")).Outcome);
        Assert.Single(store.Creates);

        Settle(dialog);
        Assert.True(Primary(dialog).Focus());
        Press(dialog, PhysicalKey.Enter);
        await WaitAsync(window, () => model.Selected?.Id == "made1" && !window.OwnedWindows.Any(w => w.IsVisible));
        Assert.Equal(2, store.Creates.Count);
        Assert.Equal(store.Creates[0], store.Creates[1]); // same action, conversation id and folder
        Assert.Equal(1, ids);
        Assert.Equal(["made1"], store.ChatDirs.Keys.Where(k => k.StartsWith("made")).ToArray());
        Assert.False(model.HasPendingProjectRetry);

        // Reopening after success starts fresh and editable.
        dialog = await OpenNewChatAsync(f, "Alpha");
        Assert.False(Folder(dialog).IsReadOnly);
        Assert.Equal("/work/alpha", Folder(dialog).Text);
        Press(dialog, PhysicalKey.Escape);
    }

    [AvaloniaFact]
    public async Task RejectedCreateKeepsSelectionAndAllowsAnEditableRetry()
    {
        await using var f = await Fixture.StartAsync();
        f.Store.RejectNext = true;
        var dialog = await OpenNewChatAsync(f, "Alpha");
        Press(dialog, PhysicalKey.Enter);
        await WaitAsync(f.Window, () => f.Store.Creates.Count == 1 && !f.Model.ChangingProjects);
        Assert.True(dialog.IsVisible);
        Assert.False(Folder(dialog).IsReadOnly); // a definite refusal clears the pending identity
        Assert.Equal(WorkspaceViewModel.ProjectsRejected, f.Model.Status);
        Assert.Equal("mine", f.Model.Selected?.Id);
        Assert.Equal(["mine"], f.Model.Chats.Select(c => c.Id).ToArray());
        Press(dialog, PhysicalKey.Escape);
    }

    [AvaloniaFact]
    public async Task CreatedChatThatCannotBeOpenedIsReportedNotRecreated()
    {
        await using var f = await Fixture.StartAsync(addSaved: true);
        var (window, model, store) = (f.Window, f.Model, f.Store);
        model.NewConversationId = () => "made1";
        // Hold a resume of another chat open so selection is locked (ChangingChat).
        model.Selected = model.Chats.Single(c => c.Id == "saved");
        await model.HistoryLoaded;
        f.HoldResume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var resuming = model.ResumeChat();
        await WaitAsync(window, () => model.ChangingChat);

        var made = await model.NewChatInProjectAsync("p-alpha", "/work/locked");
        Assert.Equal(new ProjectChatResult(ProjectOutcome.Applied, "made1", "/work/locked"), made);
        Assert.Equal(WorkspaceViewModel.ProjectChatNotOpened, model.Status);
        Assert.Equal("saved", model.Selected?.Id); // the in-flight resume's selection is left alone
        Assert.Contains(model.Chats, c => c.Id == "made1"); // the row exists to select later
        Assert.False(model.HasPendingProjectRetry);         // nothing left to replay
        Assert.Single(store.Creates);
        Assert.Empty(f.Acquired);

        f.HoldResume.SetException(new IOException("synthetic"));
        await resuming;
        model.Selected = model.Chats.Single(c => c.Id == "made1");
        Assert.Equal("made1", model.Selected?.Id);
        Assert.Single(store.Creates);
    }

    [AvaloniaFact]
    public async Task MenuOffersNewChatFirstAndOlderAgentsHaveNone()
    {
        await using (var f = await Fixture.StartAsync())
        {
            var menu = OpenMenu(f.Window, Header(f.Window, "Alpha"));
            Assert.Equal("New chat in project…", Items(menu)[0].Header);
            menu.Close();
        }
        await using (var older = await Fixture.StartAsync(older: true))
        {
            Assert.DoesNotContain(Buttons(older.Window), b => Name(b) is "Expand Alpha" or "Collapse Alpha");
            Assert.Equal(ProjectOutcome.Unsupported, (await older.Model.NewChatInProjectAsync("p-alpha", "/work/x")).Outcome);
            Assert.Empty(older.Store.Creates);
        }
    }

    // ---- helpers ----

    private static async Task<Window> OpenNewChatAsync(Fixture f, string project)
    {
        var menu = OpenMenu(f.Window, Header(f.Window, project));
        Activate(Items(menu).Single(i => (string?)i.Header == "New chat in project…"));
        return await DialogAsync(f.Window, "New chat in project");
    }

    private static TextBox Folder(Window dialog) =>
        Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>(), t => AutomationProperties.GetName(t) == "Starting folder");

    private static string? Name(Control c) => AutomationProperties.GetName(c);

    private static Button[] Buttons(Window window) =>
        window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();

    // Matches a group header by project name whether it is expanded or collapsed.
    private static Button Header(Window window, string project) =>
        Assert.Single(Buttons(window), b => b.DataContext is SidebarEntry { FoldableHeader: true, ArchiveHeader: false } &&
            Name(b) is { } n && (n == "Expand " + project || n == "Collapse " + project));

    private static MenuItem[] Items(ContextMenu menu) => menu.Items.OfType<MenuItem>().ToArray();

    private static ContextMenu OpenMenu(Window window, Control target)
    {
        Assert.True(target.Focus(NavigationMethod.Tab));
        Press(window, PhysicalKey.F10, RawInputModifiers.Shift);
        var menu = Assert.IsType<ContextMenu>(target.ContextMenu);
        Assert.True(menu.IsOpen);
        return menu;
    }

    private static void Activate(MenuItem item)
    {
        Settle(item);
        Assert.True(item.Focus(NavigationMethod.Tab));
        var top = Assert.IsAssignableFrom<TopLevel>(TopLevel.GetTopLevel(item));
        top.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        top.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Settle(Visual visual)
    {
        Dispatcher.UIThread.RunJobs();
        TopLevel.GetTopLevel(visual)?.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Press(TopLevel top, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        top.KeyPressQwerty(key, modifiers);
        if (top is Window { IsVisible: false }) return;
        top.KeyReleaseQwerty(key, modifiers);
        Settle(top);
    }

    private static Button Primary(Window dialog) =>
        Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), b => b.IsDefault);

    private static async Task<Window> DialogAsync(Window owner, string title)
    {
        Window? found = null;
        await WaitAsync(owner, () => (found = owner.OwnedWindows.FirstOrDefault(w => w.Title == title && w.IsVisible)) != null);
        Settle(found!);
        return found!;
    }

    private static async Task WaitAsync(Window window, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        do
        {
            Settle(window);
            if (condition()) return;
            await Task.Delay(10);
        } while (DateTime.UtcNow < deadline);
        Assert.Fail("The project chat did not settle.");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly HomeScope home = new();
        private readonly CancellationTokenSource lifetime = new();
        public Store Store { get; } = new();
        public required WorkspaceViewModel Model { get; init; }
        public MainWindow Window { get; private set; } = null!;
        public List<string> Acquired { get; } = [];
        public List<string> Resumed { get; } = [];
        public List<(string Id, string Text)> Sends { get; } = [];
        public TaskCompletionSource<IAgentSession>? HoldResume { get; set; }

        public static async Task<Fixture> StartAsync(bool older = false, bool addSaved = false)
        {
            var f = new Fixture { Model = new WorkspaceViewModel { LateTitleDelays = [] } };
            try
            {
                f.Store.Older = older;
                if (addSaved) f.Store.Listed.Add(new("saved", "Saved chat", "/work/saved", "", Now.AddMinutes(-3)));
                f.Model.AdoptChat = _ => { };
                f.Model.AcquireChat = _ => { f.Acquired.Add("acquire"); throw new InvalidOperationException(); };
                f.Model.ResumeOwner = (id, _) =>
                {
                    f.Resumed.Add(id);
                    return f.HoldResume?.Task ?? Task.FromResult<IAgentSession>(new Session(f.Store, id, f.Sends));
                };
                var nav = new ChatNavigation(Path.Combine(f.home.Folder.FullName, "nav", "chat-navigation.json"));
                await f.Model.ConfigureNavigationAsync("project-chat", nav);
                await f.Model.LoadAsync(new Session(f.Store, "mine", f.Sends), "project-chat", f.lifetime.Token);
                await f.Model.HistoryLoaded;
                await f.Model.RefreshProjectsAsync();
                f.Window = new MainWindow { DataContext = f.Model, Width = 1440, Height = 860 };
                f.Window.Show();
                Settle(f.Window);
                return f;
            }
            catch
            {
                await f.DisposeAsync();
                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            HoldResume?.TrySetCanceled();
            lifetime.Cancel();
            foreach (var owned in Window?.OwnedWindows.ToArray() ?? []) owned.Close();
            Window?.Close();
            lifetime.Dispose();
            home.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    // HOME and USERPROFILE point at a throwaway folder for the test.
    private sealed class HomeScope : IDisposable
    {
        private readonly string? home = Environment.GetEnvironmentVariable("HOME");
        private readonly string? profile = Environment.GetEnvironmentVariable("USERPROFILE");
        public DirectoryInfo Folder { get; } = Directory.CreateTempSubdirectory("cercano-project-chat-home-");

        public HomeScope()
        {
            Environment.SetEnvironmentVariable("HOME", Folder.FullName);
            Environment.SetEnvironmentVariable("USERPROFILE", Folder.FullName);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("HOME", home);
            Environment.SetEnvironmentVariable("USERPROFILE", profile);
            try { Folder.Delete(recursive: true); } catch (IOException) { }
        }
    }

    // In-memory project store with CreateProjectChat replay by action id, like the agent.
    private sealed class Store
    {
        private readonly Dictionary<string, (string Name, string Dir)> projects = new(StringComparer.Ordinal)
        {
            ["p-alpha"] = ("Alpha", "/work/alpha"),
            ["p-empty"] = ("Empty", ""),
        };
        private readonly Dictionary<string, string> membership = new(StringComparer.Ordinal) { ["mine"] = "p-alpha" };
        private readonly Dictionary<string, Wire.CreateProjectChatResponse> replies = new(StringComparer.Ordinal);
        public List<ChatSummary> Listed { get; } = [new("mine", "Mine", "/work/mine", "", Now)];
        public Dictionary<string, string> ChatDirs { get; } = new(StringComparer.Ordinal) { ["mine"] = "/work/mine" };
        public List<Wire.CreateProjectChatRequest> Creates { get; } = [];
        public bool Older { get; set; }
        public int DropNextAnswers { get; set; }
        public bool RejectNext { get; set; }
        public long Revision { get; private set; } = 7;

        public Wire.ProjectSnapshot Snapshot()
        {
            var s = new Wire.ProjectSnapshot { Revision = Revision };
            foreach (var (id, p) in projects.OrderBy(p => p.Key, StringComparer.Ordinal))
                s.Projects.Add(new Wire.ProjectSummary { Id = id, Name = p.Name, DefaultDir = p.Dir, MemberCount = membership.Values.Count(v => v == id) });
            foreach (var (c, p) in membership.OrderBy(m => m.Key, StringComparer.Ordinal))
                s.Memberships.Add(new Wire.ProjectMembership { ConversationId = c, ProjectId = p });
            return s;
        }

        public Wire.CreateProjectChatResponse Create(Wire.CreateProjectChatRequest r)
        {
            Creates.Add(r.Clone());
            if (RejectNext)
            {
                RejectNext = false;
                throw new RpcException(new(StatusCode.InvalidArgument, "private detail"));
            }
            if (!replies.TryGetValue(r.ActionId, out var reply))
            {
                if (r.ExpectedRevision != Revision) throw new RpcException(new(StatusCode.Aborted, "stale"));
                var dir = r.WorkDir.Length != 0 ? r.WorkDir : projects[r.ProjectId].Dir;
                if (!Path.IsPathFullyQualified(dir) || ChatDirs.ContainsKey(r.ConversationId))
                    throw new RpcException(new(StatusCode.InvalidArgument, "bad chat"));
                ChatDirs[r.ConversationId] = dir;
                membership[r.ConversationId] = r.ProjectId;
                Revision++;
                reply = replies[r.ActionId] = new Wire.CreateProjectChatResponse
                {
                    ConversationId = r.ConversationId, WorkDir = dir,
                    Result = new() { ActionId = r.ActionId, Kind = "create_chat", Label = "Undo new chat", Revision = Revision, ProjectId = r.ProjectId },
                    Snapshot = Snapshot(),
                };
            }
            if (DropNextAnswers > 0)
            {
                DropNextAnswers--;
                throw new RpcException(new(StatusCode.Unavailable, "answer lost"));
            }
            return reply.Clone();
        }
    }

    private sealed class Session(Store store, string pin, List<(string Id, string Text)> sends) : IAgentSession, IProjectSession, ITurnSession
    {
        public string? PinnedConversation => pin;

        private async Task<T> Call<T>(Func<T> apply)
        {
            await Task.Yield();
            if (store.Older) throw new RpcException(new(StatusCode.Unimplemented, ""));
            return apply();
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(store.Listed.ToArray());
        public Task<Wire.ProjectSnapshot> GetProjectSnapshotAsync(CancellationToken token) => Call(store.Snapshot);
        public Task<Wire.ProjectMutationResponse> MutateProjectsAsync(Wire.ProjectMutationRequest request, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<Wire.ProjectMutationResponse> UndoProjectActionAsync(Wire.UndoProjectActionRequest request, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<Wire.CreateProjectChatResponse> CreateProjectChatAsync(Wire.CreateProjectChatRequest request, CancellationToken token) =>
            Call(() => store.Create(request));

        public IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token)
        {
            sends.Add((id, text));
            return AsyncEnumerable.Repeat(new Wire.StreamProcessResponse
            {
                FinalResponse = new Wire.ProcessRequestResponse { Output = "Done" }
            }, 1);
        }

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
