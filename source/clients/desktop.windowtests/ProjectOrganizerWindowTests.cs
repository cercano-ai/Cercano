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

// Phase 3 item 2 in the real window: create, rename, default directory and delete projects,
// Move to project (including Unfiled) from the keyboard, and drag a chat onto a group header
// with the pointer. Synthetic chats, an in-memory project store, a temporary navigation file
// and an isolated HOME only; no agent, account or user data is touched.
public sealed partial class ProjectOrganizerWindowTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly ChatSummary[] Chats =
    [
        new("a1", "Filed one", "/work/repo-a", "", Now),
        new("a2", "Filed two", "/work/repo-b", "", Now.AddMinutes(-1)),
        new("loose", "Loose chat", "/work/repo-b", "", Now.AddMinutes(-2)),
    ];

    [AvaloniaFact]
    public async Task CreateRenameSetDirectoryAndDeleteProjectsFromTheKeyboard()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model, store) = (f.Window, f.Model, f.Store);

        // Create: the sidebar button opens a dialog; Enter confirms name and optional directory.
        var create = Assert.Single(Buttons(window), b => Name(b) == "New project");
        Assert.True(create.Focus(NavigationMethod.Tab));
        Press(window, PhysicalKey.Enter);
        var dialog = await DialogAsync(window, "New project");
        dialog.KeyTextInput("Beta");
        Settle(dialog);
        var dir = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>(), t => AutomationProperties.GetName(t) == "Default directory (optional)");
        dir.Focus();
        dialog.KeyTextInput("relative/path");
        Settle(dialog);
        Assert.False(Primary(dialog).IsEnabled); // relative directories are refused before sending
        dir.Text = "/work/beta";
        Settle(dialog);
        Press(dialog, PhysicalKey.Enter);
        await WaitAsync(window, () => model.Projects.Projects.Any(p => p.Name == "Beta"));
        Assert.Equal("/work/beta", model.Projects.Projects.Single(p => p.Name == "Beta").DefaultDir);
        Assert.Contains("Expand Beta", HeaderNames(window));
        Assert.Equal("Undo create “Beta”", model.ProjectUndoLabel); // hook for the labeled Undo (item 4)

        // Rename from the header's keyboard menu (Shift+F10).
        var menu = OpenMenu(window, Header(window, "Expand Beta"));
        Assert.Equal(["New chat in project…", "Rename project…", "Default directory…", "Delete project…"], Items(menu).Select(i => i.Header as string));
        Activate(Items(menu).Single(i => (string?)i.Header == "Rename project…"));
        dialog = await DialogAsync(window, "Rename project");
        var name = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>());
        Assert.Equal("Beta", name.Text);
        Assert.Equal("Beta", name.SelectedText);
        dialog.KeyTextInput("Gamma");
        Settle(dialog);
        Press(dialog, PhysicalKey.Enter);
        await WaitAsync(window, () => model.Projects.Projects.Any(p => p.Name == "Gamma"));
        Assert.Contains("Expand Gamma", HeaderNames(window));

        // Default directory: change, then clear.
        menu = OpenMenu(window, Header(window, "Expand Gamma"));
        Activate(Items(menu).Single(i => (string?)i.Header == "Default directory…"));
        dialog = await DialogAsync(window, "Default directory");
        var path = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>());
        Assert.Equal("/work/beta", path.Text);
        path.Text = "";
        Settle(dialog);
        Press(dialog, PhysicalKey.Enter);
        await WaitAsync(window, () => model.Projects.Projects.Single(p => p.Name == "Gamma").DefaultDir.Length == 0);

        // Delete states that chats become Unfiled and are never deleted.
        menu = OpenMenu(window, Header(window, "Expand Alpha"));
        Activate(Items(menu).Single(i => (string?)i.Header == "Delete project…"));
        dialog = await DialogAsync(window, "Delete project");
        var text = string.Join(" ", dialog.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
        Assert.Contains("“Alpha”", text);
        Assert.Contains("2 chats move to Unfiled", text);
        Assert.Contains("No chats are deleted", text);
        var confirm = Primary(dialog);
        Assert.Equal("Delete project", confirm.Content);
        Assert.True(confirm.Focus());
        Press(dialog, PhysicalKey.Space);
        await WaitAsync(window, () => model.Projects.Projects.All(p => p.Name != "Alpha"));
        Assert.Null(model.Projects.ProjectOf("a1"));
        Assert.Null(model.Projects.ProjectOf("a2"));
        Assert.Equal(3, model.Chats.Count()); // chats are kept
        Assert.DoesNotContain("Expand Alpha", HeaderNames(window));
        Assert.Contains("Unfiled", model.Status);
        Assert.Equal("Undo delete “Alpha”", model.ProjectUndoLabel);
        Assert.Equal("/work/repo-a", model.Chats.Single(c => c.Id == "a1").Project); // directory untouched
    }

    [AvaloniaFact]
    public async Task CancelledDeleteChangesNothing()
    {
        await using var f = await Fixture.StartAsync();
        var revision = f.Store.Revision;
        var menu = OpenMenu(f.Window, Header(f.Window, "Expand Alpha"));
        Activate(Items(menu).Single(i => (string?)i.Header == "Delete project…"));
        var dialog = await DialogAsync(f.Window, "Delete project");
        Press(dialog, PhysicalKey.Escape);
        await WaitAsync(f.Window, () => !f.Window.OwnedWindows.Any());
        Assert.Equal(revision, f.Store.Revision);
        Assert.Equal(0, f.Store.Applies);
    }

    [AvaloniaFact]
    public async Task MoveToProjectFromTheKeyboardIncludesUnfiled()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model) = (f.Window, f.Model);
        Click(window, Header(window, "Expand Unfiled"));
        var open = ChatButton(window, "Loose chat");
        Assert.True(open.Focus(NavigationMethod.Tab));
        var menu = OpenMenu(window, open);
        var move = Assert.Single(Items(menu), i => (string?)i.Header == "Move to project");
        var targets = move.Items.OfType<MenuItem>().ToArray();
        Assert.Equal(["Alpha", "Empty", "Unfiled"], targets.Select(i => i.Header as string));
        Assert.False(targets[2].IsEnabled); // already Unfiled
        Activate(targets[0]);
        await WaitAsync(window, () => model.Projects.ProjectOf("loose") == f.Alpha);
        Assert.Equal("/work/repo-b", model.Chats.Single(c => c.Id == "loose").Project);

        Click(window, Header(window, "Expand Alpha"));
        menu = OpenMenu(window, ChatButton(window, "Loose chat"));
        targets = Items(menu).Single(i => (string?)i.Header == "Move to project").Items.OfType<MenuItem>().ToArray();
        Assert.False(targets[0].IsEnabled); // already in Alpha
        Activate(targets.Single(t => (string?)t.Header == "Unfiled"));
        await WaitAsync(window, () => model.Projects.ProjectOf("loose") == null && f.Store.Applies == 2);
        Assert.Equal("Undo move chat", model.ProjectUndoLabel); // each manual move is its own action
    }

    [AvaloniaFact]
    public async Task DragChatOntoGroupHeadersWithThePointer()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model) = (f.Window, f.Model);
        Click(window, Header(window, "Expand Unfiled"));
        var selected = model.Selected?.Id;

        // Onto Unfiled (shown while it holds a chat), then onto another project.
        Click(window, Header(window, "Expand Alpha"));
        Drag(window, ChatButton(window, "Filed one"), Header(window, "Collapse Unfiled"));
        await WaitAsync(window, () => model.Projects.ProjectOf("a1") == null);
        Assert.Equal(selected, model.Selected?.Id); // a drag is not a click: nothing opened
        Assert.Equal("/work/repo-a", model.Chats.Single(c => c.Id == "a1").Project);

        Drag(window, ChatButton(window, "Loose chat"), Header(window, "Expand Empty"));
        await WaitAsync(window, () => model.Projects.ProjectOf("loose") == f.Empty);
        Assert.Equal("/work/repo-b", model.Chats.Single(c => c.Id == "loose").Project);
        Assert.Equal(2, f.Store.Applies);
        Assert.Equal("Undo move chat", model.ProjectUndoLabel);

        // Dropping back onto its own group, or releasing outside a header, changes nothing.
        Drag(window, ChatButton(window, "Filed two"), Header(window, "Collapse Alpha"));
        Drag(window, ChatButton(window, "Filed two"), Assert.IsAssignableFrom<Control>(window.FindControl<Control>("SidebarRecap")));
        Settle(window);
        Assert.Equal(f.Alpha, model.Projects.ProjectOf("a2"));
        Assert.Equal(2, f.Store.Applies);
    }

    [AvaloniaFact]
    public async Task AWaitingChatKeepsItsMenuAndDragsFromTheNeedsInputSection()
    {
        await using var f = await Fixture.StartAsync(waiting: "loose");
        var (window, model) = (f.Window, f.Model);
        var open = ChatButton(window, "Loose chat"); // one copy, above the list
        Assert.True(window.FindControl<ListBox>("NeedsInputList")!.IsVisualAncestorOf(open));
        var menu = OpenMenu(window, open);
        Assert.Equal(["Move to project"], Items(menu).Select(i => i.Header as string));
        menu.Close();
        var selected = model.Selected?.Id;
        Drag(window, open, Header(window, "Expand Empty"));
        await WaitAsync(window, () => model.Projects.ProjectOf("loose") == f.Empty);
        Assert.Equal(selected, model.Selected?.Id);
        Assert.True(model.NeedsInput("loose"));
    }

    [AvaloniaFact]
    public async Task RightClickOpensTheSameMenus()
    {
        await using var f = await Fixture.StartAsync();
        var window = f.Window;
        var header = Header(window, "Expand Empty");
        RightClick(window, header);
        var menu = Assert.IsType<ContextMenu>(header.ContextMenu);
        Assert.True(menu.IsOpen);
        Assert.Equal(4, Items(menu).Length);
        menu.Close();
        // Unfiled is not a project: no project actions, only Organize projects (Phase 5 item 1).
        var unfiled = Header(window, "Expand Unfiled");
        RightClick(window, unfiled);
        menu = Assert.IsType<ContextMenu>(unfiled.ContextMenu);
        Assert.True(menu.IsOpen);
        Assert.Equal(["Organize projects…"], Items(menu).Select(i => i.Header as string));
    }

    [AvaloniaFact]
    public async Task OlderAgentHasNoProjectControls()
    {
        await using var f = await Fixture.StartAsync(older: true);
        var window = f.Window;
        Assert.DoesNotContain(Buttons(window), b => Name(b) == "New project");
        Click(window, Header(window, "Expand /work/repo-b"));
        var open = ChatButton(window, "Loose chat");
        Assert.True(open.Focus(NavigationMethod.Tab));
        Press(window, PhysicalKey.F10, RawInputModifiers.Shift);
        Assert.False(open.ContextMenu is { IsOpen: true });
        Drag(window, open, Header(window, "Collapse /work/repo-b"));
        Assert.Equal(0, f.Store.Applies);
    }

    // ---- helpers ----

    private static string? Name(Control c) => AutomationProperties.GetName(c);

    private static Button[] Buttons(Window window) =>
        window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();

    private static Button[] Headers(Window window) =>
        Buttons(window).Where(b => b.DataContext is SidebarEntry { FoldableHeader: true, ArchiveHeader: false }).ToArray();

    private static string?[] HeaderNames(Window window) => Headers(window).Select(Name).ToArray();

    private static Button Header(Window window, string name)
    {
        return Assert.Single(Headers(window), b => Name(b) == name);
    }

    private static Button ChatButton(Window window, string title) =>
        Assert.Single(Buttons(window), b => b.Classes.Contains("chat-open") && b.DataContext is SidebarEntry { Chat.Title: var t } && t == title);

    private static MenuItem[] Items(ContextMenu menu) => menu.Items.OfType<MenuItem>().ToArray();

    private static ContextMenu OpenMenu(Window window, Control target)
    {
        Assert.True(target.Focus(NavigationMethod.Tab));
        Press(window, PhysicalKey.F10, RawInputModifiers.Shift);
        var menu = Assert.IsType<ContextMenu>(target.ContextMenu);
        Assert.True(menu.IsOpen);
        return menu;
    }

    // Keyboard activation of a menu item inside its popup.
    private static void Activate(MenuItem item)
    {
        Settle(item);
        if (item.Parent is MenuItem parent)
        {
            parent.IsSubMenuOpen = true;
            Settle(parent);
        }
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
        if (top is Window { IsVisible: false }) return; // the press closed this dialog
        top.KeyReleaseQwerty(key, modifiers);
        Settle(top);
    }

    private static Point Center(Window window, Control c) =>
        c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window)!.Value;

    private static void Click(Window window, Control c)
    {
        var p = Center(window, c);
        window.MouseMove(p);
        window.MouseDown(p, MouseButton.Left);
        window.MouseUp(p, MouseButton.Left);
        Settle(window);
    }

    private static void RightClick(Window window, Control c)
    {
        var p = Center(window, c);
        window.MouseMove(p);
        window.MouseDown(p, MouseButton.Right);
        window.MouseUp(p, MouseButton.Right);
        Settle(window);
    }

    private static void Drag(Window window, Control from, Control to)
    {
        var start = Center(window, from);
        var end = Center(window, to);
        window.MouseMove(start);
        window.MouseDown(start, MouseButton.Left);
        for (var i = 1; i <= 4; i++)
            window.MouseMove(start + (end - start) * (i / 4.0), RawInputModifiers.LeftMouseButton);
        Settle(window);
        window.MouseUp(end, MouseButton.Left);
        Settle(window);
    }

    private static Button Primary(Window dialog) =>
        Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), b => b.IsDefault || b.Classes.Contains("action-danger"));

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
        Assert.Fail("The project change did not settle.");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly HomeScope home = new();
        private readonly CancellationTokenSource lifetime = new();
        public Store Store { get; } = new();
        public string Alpha => "p-alpha";
        public string Empty => "p-empty";
        public required WorkspaceViewModel Model { get; init; }
        public MainWindow Window { get; private set; } = null!;

        public static async Task<Fixture> StartAsync(bool older = false, string? waiting = null)
        {
            var f = new Fixture { Model = new WorkspaceViewModel { LateTitleDelays = [] } };
            try
            {
                f.Store.Older = older;
                f.Store.Waiting = waiting;
                var nav = new ChatNavigation(Path.Combine(f.home.Folder.FullName, "nav", "chat-navigation.json"));
                await f.Model.ConfigureNavigationAsync("organizer", nav);
                await f.Model.LoadAsync(new Session(f.Store), "organizer", f.lifetime.Token);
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
        public DirectoryInfo Folder { get; } = Directory.CreateTempSubdirectory("cercano-organizer-home-");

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

    // In-memory project store: one revision, ABORTED on a stale revision, newest-first Undo labels.
    private sealed class Store
    {
        private readonly Dictionary<string, (string Name, string Dir)> projects = new(StringComparer.Ordinal)
        {
            ["p-alpha"] = ("Alpha", ""),
            ["p-empty"] = ("Empty", "/work/empty"),
        };
        private readonly Dictionary<string, string> membership = new(StringComparer.Ordinal) { ["a1"] = "p-alpha", ["a2"] = "p-alpha" };
        private readonly List<(string Action, string Label)> history = [];
        private int next;
        public bool Older { get; set; }
        public string? Waiting { get; set; } // a chat the agent lists as paused
        public long Revision { get; private set; } = 4;
        public int Applies { get; private set; }

        public Wire.ProjectSnapshot Snapshot()
        {
            var s = new Wire.ProjectSnapshot { Revision = Revision };
            foreach (var (id, p) in projects.OrderBy(p => p.Key, StringComparer.Ordinal))
                s.Projects.Add(new Wire.ProjectSummary { Id = id, Name = p.Name, DefaultDir = p.Dir, MemberCount = membership.Values.Count(v => v == id) });
            foreach (var (c, p) in membership.OrderBy(m => m.Key, StringComparer.Ordinal))
                s.Memberships.Add(new Wire.ProjectMembership { ConversationId = c, ProjectId = p });
            if (history.LastOrDefault() is { Action: not null } top)
                s.NextUndo = new Wire.ProjectUndoStep { ActionId = top.Action, Kind = "action", Label = top.Label, Seq = history.Count };
            return s;
        }

        public Wire.ProjectMutationResponse Mutate(Wire.ProjectMutationRequest r)
        {
            if (r.ExpectedRevision != Revision) throw new RpcException(new(StatusCode.Aborted, "stale"));
            string label, project = "";
            switch (r.ChangeCase)
            {
                case Wire.ProjectMutationRequest.ChangeOneofCase.Create:
                    project = "p" + ++next;
                    projects[project] = (r.Create.Name, r.Create.DefaultDir);
                    label = $"Undo create “{r.Create.Name}”";
                    break;
                case Wire.ProjectMutationRequest.ChangeOneofCase.Rename:
                    var old = projects[project = r.Rename.ProjectId];
                    projects[project] = old with { Name = r.Rename.Name };
                    label = $"Undo rename “{old.Name}”";
                    break;
                case Wire.ProjectMutationRequest.ChangeOneofCase.SetDefaultDir:
                    var named = projects[project = r.SetDefaultDir.ProjectId];
                    projects[project] = named with { Dir = r.SetDefaultDir.DefaultDir };
                    label = $"Undo default directory for “{named.Name}”";
                    break;
                case Wire.ProjectMutationRequest.ChangeOneofCase.Delete:
                    var gone = projects[project = r.Delete.ProjectId];
                    projects.Remove(project);
                    foreach (var m in membership.Where(m => m.Value == project).Select(m => m.Key).ToArray()) membership.Remove(m);
                    label = $"Undo delete “{gone.Name}”";
                    break;
                case Wire.ProjectMutationRequest.ChangeOneofCase.Move:
                    if (r.Move.ProjectId.Length == 0) membership.Remove(r.Move.ConversationId);
                    else membership[r.Move.ConversationId] = r.Move.ProjectId;
                    label = "Undo move chat";
                    break;
                default:
                    throw new RpcException(new(StatusCode.InvalidArgument, "unsupported"));
            }
            Revision++;
            Applies++;
            history.Add((r.ActionId, label));
            return new Wire.ProjectMutationResponse
            {
                Result = new() { ActionId = r.ActionId, Kind = "action", Label = label, Revision = Revision, ProjectId = project },
                Snapshot = Snapshot(),
            };
        }
    }

    private sealed class Session(Store store) : IAgentSession, IProjectSession
    {
        private async Task<T> Call<T>(Func<T> apply)
        {
            await Task.Yield();
            if (store.Older) throw new RpcException(new(StatusCode.Unimplemented, ""));
            return apply();
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>(Chats.Select(c => c with { Paused = c.Id == store.Waiting }).ToArray());
        public Task<Wire.ProjectSnapshot> GetProjectSnapshotAsync(CancellationToken token) => Call(store.Snapshot);
        public Task<Wire.ProjectMutationResponse> MutateProjectsAsync(Wire.ProjectMutationRequest request, CancellationToken token) =>
            Call(() => store.Mutate(request));
        public Task<Wire.ProjectMutationResponse> UndoProjectActionAsync(Wire.UndoProjectActionRequest request, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<Wire.CreateProjectChatResponse> CreateProjectChatAsync(Wire.CreateProjectChatRequest request, CancellationToken token) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
