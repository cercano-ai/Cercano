using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Grpc.Core;
using Wire = global::Agent;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Project Undo in the real window: with no visible Undo row, Cmd/Ctrl+Z outside text fields
// reverses only the newest shared project action (including a dragged move). Composer Undo stays with the text editor, a refused Undo changes nothing
// and says why, and filing never touches running replies, archive state or chat directories.
// Synthetic chats, an in-memory project store and an isolated HOME only.
public sealed class ProjectUndoWindowTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [AvaloniaFact]
    public async Task UndoShortcutReversesTheNewestActionOneAtATime()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model, store) = (f.Window, f.Model, f.Store);
        Assert.Null(model.ProjectUndoLabel);
        UndoByKey(window); // nothing to undo yet: the chord does nothing
        Assert.Empty(store.Undos);

        Assert.Equal(ProjectOutcome.Applied, await model.MoveChatToProjectAsync(Chat(model, "loose"), f.Alpha));
        Assert.Equal(ProjectOutcome.Applied, await model.RenameProjectAsync(f.Alpha, "Renamed"));
        Settle(window);
        Assert.Equal("Undo rename “Alpha”", model.ProjectUndoLabel);
        Assert.Null(UndoButton(window)); // no visible Undo row

        UndoByKey(window);
        await WaitAsync(window, () => model.Projects.Projects.Any(p => p.Name == "Alpha"));
        Assert.Equal(f.Alpha, model.Projects.ProjectOf("loose")); // the older move is untouched
        Assert.Equal("Undo move chat", model.ProjectUndoLabel);

        UndoByKey(window);
        await WaitAsync(window, () => model.Projects.ProjectOf("loose") == null);
        Assert.Null(model.ProjectUndoLabel);
        Assert.Equal(2, store.Undos.Count);
        Assert.Equal("/work/repo-b", Chat(model, "loose").Project);
    }

    [AvaloniaFact]
    public async Task UndoShortcutAfterADragReversesTheMoveWithNoVisibleUndoRow()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model, store) = (f.Window, f.Model, f.Store);
        Click(window, Header(window, "Expand Unfiled"));
        Click(window, Header(window, "Expand Empty"));
        Drag(window, ChatButton(window, "Loose chat"), Header(window, "Collapse Empty"));
        await WaitAsync(window, () => model.Projects.ProjectOf("loose") == f.Empty);
        Assert.Equal("Undo move chat", model.ProjectUndoLabel); // history is kept
        Assert.Null(UndoButton(window));                        // but no sidebar Undo row
        Assert.DoesNotContain(VisibleTexts(window), t => t.StartsWith("Undo "));

        UndoByKey(window);
        await WaitAsync(window, () => model.Projects.ProjectOf("loose") == null);
        Assert.Single(store.Undos);
        Assert.Null(model.ProjectUndoLabel);
        UndoByKey(window); // nothing left: no request, no error shown
        Settle(window);
        Assert.Single(store.Undos);
    }

    [AvaloniaFact]
    public async Task ComposerUndoStaysWithTheTextEditor()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model, store) = (f.Window, f.Model, f.Store);
        Assert.Equal(ProjectOutcome.Applied, await model.MoveChatToProjectAsync(Chat(model, "loose"), f.Alpha));
        Settle(window);
        Assert.Equal("Undo move chat", model.ProjectUndoLabel);

        var field = Assert.IsAssignableFrom<TextBox>(window.FindControl<ChatEditor>("Composer")!.Child);
        Assert.True(field.Focus());
        window.KeyTextInput("draft");
        Settle(window);
        window.KeyTextInput(" more");
        Settle(window);
        Assert.Equal("draft more", model.Draft);
        var gesture = Application.Current?.PlatformSettings?.HotkeyConfiguration.Undo.FirstOrDefault()
            ?? new KeyGesture(Key.Z, KeyModifiers.Control);
        Press(window, gesture.Key, PhysicalKeyFor(gesture.Key), Raw(gesture.KeyModifiers));
        Assert.NotEqual("draft more", model.Draft); // the editor handled its own Undo
        Assert.Empty(store.Undos);                   // the project action is untouched
        Assert.Equal(f.Alpha, model.Projects.ProjectOf("loose"));
        Assert.Equal("Undo move chat", model.ProjectUndoLabel);
        Assert.True(field.IsFocused);

        // Even once the editor has nothing left to undo, the chord never reaches the project.
        for (var i = 0; i < 5; i++) Press(window, gesture.Key, PhysicalKeyFor(gesture.Key), Raw(gesture.KeyModifiers));
        Assert.Empty(store.Undos);
        Assert.Equal(f.Alpha, model.Projects.ProjectOf("loose"));
    }

    [AvaloniaFact]
    public async Task RefusedUndoChangesNothingAndExplainsTheConflict()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model, store) = (f.Window, f.Model, f.Store);
        Assert.Equal(ProjectOutcome.Applied, await model.MoveChatToProjectAsync(Chat(model, "loose"), f.Empty));
        Settle(window);
        var revision = store.Revision;
        store.RefuseUndo = ["Chat was moved by another client."];

        UndoByKey(window);
        var feedback = window.FindControl<TextBlock>("ProjectUndoFeedback")!;
        await WaitAsync(window, () => feedback.IsVisible);
        Assert.Contains("Nothing was undone", feedback.Text);
        Assert.Contains("Chat was moved by another client.", feedback.Text);
        Assert.Equal(revision, store.Revision);
        Assert.Equal(f.Empty, model.Projects.ProjectOf("loose"));
        Assert.Equal("Undo move chat", model.ProjectUndoLabel); // still undoable

        // A stale target (another client acted first) is refused and refreshed, never applied twice.
        store.ExternalMove("a2", null);
        await model.RefreshProjectsAsync();
        Settle(window);
        Assert.Equal("Undo external move", model.ProjectUndoLabel);
        Assert.False(feedback.IsVisible); // the refusal no longer describes the shown action
        UndoByKey(window);
        await WaitAsync(window, () => model.Projects.ProjectOf("a2") == f.Alpha);
        Assert.Equal(f.Empty, model.Projects.ProjectOf("loose"));
    }

    [AvaloniaFact]
    public async Task MoveAndUndoDuringARunningReplyLeaveTheTurnAlone()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model, store) = (f.Window, f.Model, f.Store);
        model.Selected = Chat(model, "mine");
        model.Draft = "first";
        var turn = model.Submit();
        await f.Session.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitAsync(window, () => model.CanStop);
        model.Draft = "unsent draft";
        var transcript = model.Transcript;

        Assert.Equal(ProjectOutcome.Applied, await model.MoveChatToProjectAsync(Chat(model, "mine"), f.Empty));
        Settle(window);
        UndoByKey(window);
        await WaitAsync(window, () => store.Undos.Count == 1 && !model.ChangingProjects);
        Assert.Equal(f.Alpha, model.Projects.ProjectOf("mine"));
        Assert.True(model.CanStop);                    // reply still streaming
        Assert.Equal("unsent draft", model.Draft);
        Assert.Same(transcript, model.Transcript);
        Assert.Equal("mine", model.Selected?.Id);
        Assert.Equal("/work/repo-a", Chat(model, "mine").Project);
        Assert.Equal(["first"], f.Session.Sent);

        f.Session.Finish.TrySetResult();
        await turn;
        await WaitAsync(window, () => !model.CanStop);
    }

    [AvaloniaFact]
    public async Task ArchiveAndRestoreKeepMembershipAcrossUndo()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model) = (f.Window, f.Model);
        Assert.Equal(ProjectOutcome.Applied, await model.MoveChatToProjectAsync(Chat(model, "loose"), f.Empty));
        Assert.True(await model.SetChatArchivedAsync(Chat(model, "loose"), true));
        Settle(window);
        Assert.True(Chat(model, "loose").Archived);
        Assert.Equal("Undo move chat", model.ProjectUndoLabel); // archiving is not a project action

        UndoByKey(window);
        await WaitAsync(window, () => model.Projects.ProjectOf("loose") == null);
        Assert.True(Chat(model, "loose").Archived); // Undo never restores or archives
        Assert.True(await model.SetChatArchivedAsync(Chat(model, "loose"), false));
        Settle(window);
        Assert.False(Chat(model, "loose").Archived);
        Assert.Null(model.Projects.ProjectOf("loose"));
        Assert.Equal([("loose", true), ("loose", false)], f.Session.Archives);
    }

    [AvaloniaFact]
    public async Task UndoDeleteRestoresCrossDirectoryMembersAndEmptyProjects()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model) = (f.Window, f.Model);
        // Alpha holds chats from two directories; Empty has no chats.
        Assert.Equal(ProjectOutcome.Applied, await model.DeleteProjectAsync(f.Alpha));
        Settle(window);
        Assert.Null(model.Projects.ProjectOf("mine"));
        Assert.Null(model.Projects.ProjectOf("a2"));
        UndoByKey(window);
        await WaitAsync(window, () => model.Projects.Projects.Any(p => p.Id == f.Alpha));
        Assert.Equal(f.Alpha, model.Projects.ProjectOf("mine"));
        Assert.Equal(f.Alpha, model.Projects.ProjectOf("a2"));
        Assert.Equal("/work/repo-a", Chat(model, "mine").Project);
        Assert.Equal("/work/repo-b", Chat(model, "a2").Project);
        Assert.Contains(HeaderNames(window), n => n?.EndsWith("Alpha") == true);

        Assert.Equal(ProjectOutcome.Applied, await model.DeleteProjectAsync(f.Empty));
        Settle(window);
        Assert.DoesNotContain(HeaderNames(window), n => n?.EndsWith("Empty") == true);
        UndoByKey(window);
        await WaitAsync(window, () => model.Projects.Projects.Any(p => p.Id == f.Empty));
        Assert.Contains(HeaderNames(window), n => n?.EndsWith("Empty") == true); // empty project is kept
        Assert.Equal(0, model.Projects.Projects.Single(p => p.Id == f.Empty).MemberCount);
    }

    [AvaloniaFact]
    public async Task OlderAgentShowsNoProjectUndo()
    {
        await using var f = await Fixture.StartAsync(older: true);
        Assert.Null(UndoButton(f.Window));
        Assert.False(f.Window.FindControl<StackPanel>("ProjectUndoArea")!.IsEffectivelyVisible);
    }

    // ---- helpers ----

    private static ChatSummary Chat(WorkspaceViewModel model, string id) => model.Chats.Single(c => c.Id == id);

    private static Button? UndoButton(Window window) =>
        window.FindControl<Button>("SidebarProjectUndo") is { IsEffectivelyVisible: true } b ? b : null;

    // The Undo chord with focus on a sidebar control (not a text field).
    private static void UndoByKey(Window window)
    {
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "ChatList");
        Assert.True(list.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible).Focus(NavigationMethod.Tab));
        Settle(window);
        Assert.IsNotAssignableFrom<TextBox>(window.FocusManager!.GetFocusedElement());
        PressUndo(window);
    }

    private static string[] VisibleTexts(Window window) =>
        window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.Text != null).Select(t => t.Text!).ToArray();

    private static Button Header(Window window, string name) =>
        Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible &&
            b.DataContext is SidebarEntry { FoldableHeader: true, ArchiveHeader: false } && AutomationProperties.GetName(b) == name);

    private static Button ChatButton(Window window, string title) =>
        Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Classes.Contains("chat-open") &&
            b.DataContext is SidebarEntry { Chat.Title: var t } && t == title);

    private static Point Center(Window window, Control c) =>
        c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window)!.Value;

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

    // The platform Undo chord (Cmd+Z on macOS, Ctrl+Z elsewhere).
    private static void PressUndo(Window window)
    {
        var gesture = Application.Current?.PlatformSettings?.HotkeyConfiguration.Undo.FirstOrDefault()
            ?? new KeyGesture(Key.Z, KeyModifiers.Control);
        Press(window, gesture.Key, PhysicalKeyFor(gesture.Key), Raw(gesture.KeyModifiers));
    }

    private static string?[] HeaderNames(Window window) =>
        window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && b.DataContext is SidebarEntry { FoldableHeader: true, ArchiveHeader: false })
            .Select(b => AutomationProperties.GetName(b)).ToArray();

    private static RawInputModifiers Raw(KeyModifiers m) =>
        (m.HasFlag(KeyModifiers.Control) ? RawInputModifiers.Control : 0) |
        (m.HasFlag(KeyModifiers.Meta) ? RawInputModifiers.Meta : 0) |
        (m.HasFlag(KeyModifiers.Shift) ? RawInputModifiers.Shift : 0) |
        (m.HasFlag(KeyModifiers.Alt) ? RawInputModifiers.Alt : 0);

    private static PhysicalKey PhysicalKeyFor(Key key) => key switch
    {
        Key.Z => PhysicalKey.Z,
        Key.Back => PhysicalKey.Backspace,
        _ => PhysicalKey.None,
    };

    private static void Settle(Visual visual)
    {
        Dispatcher.UIThread.RunJobs();
        TopLevel.GetTopLevel(visual)?.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Press(Window window, Key key, PhysicalKey physical, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, physical, null);
        window.KeyRelease(key, modifiers, physical, null);
        Settle(window);
    }

    private static void Click(Window window, Control c)
    {
        var p = c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window)!.Value;
        window.MouseMove(p);
        window.MouseDown(p, MouseButton.Left);
        window.MouseUp(p, MouseButton.Left);
        Settle(window);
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
        Assert.Fail("The project Undo did not settle.");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly HomeScope home = new();
        private readonly CancellationTokenSource lifetime = new();
        public required Store Store { get; init; }
        public required Session Session { get; init; }
        public required WorkspaceViewModel Model { get; init; }
        public string Alpha => "p-alpha";
        public string Empty => "p-empty";
        public MainWindow Window { get; private set; } = null!;

        public static async Task<Fixture> StartAsync(bool older = false)
        {
            var store = new Store { Older = older };
            var f = new Fixture { Store = store, Session = new Session(store), Model = new WorkspaceViewModel { LateTitleDelays = [] } };
            try
            {
                var nav = new ChatNavigation(Path.Combine(f.home.Folder.FullName, "nav", "chat-navigation.json"));
                await f.Model.ConfigureNavigationAsync("project-undo", nav);
                await f.Model.LoadAsync(f.Session, "project-undo", f.lifetime.Token);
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
            Session.Finish.TrySetResult();
            lifetime.Cancel();
            foreach (var owned in Window?.OwnedWindows.ToArray() ?? []) owned.Close();
            Window?.Close();
            lifetime.Dispose();
            home.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class HomeScope : IDisposable
    {
        private readonly string? home = Environment.GetEnvironmentVariable("HOME");
        private readonly string? profile = Environment.GetEnvironmentVariable("USERPROFILE");
        public DirectoryInfo Folder { get; } = Directory.CreateTempSubdirectory("cercano-project-undo-home-");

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

    // In-memory project store with one chronological Undo history, stale-target refusal and
    // scriptable conflict refusals, mirroring the agent contract.
    private sealed class Store
    {
        private sealed record Step(string ActionId, string Label, Action Inverse);
        private readonly Dictionary<string, (string Name, string Dir)> projects = new(StringComparer.Ordinal)
        {
            ["p-alpha"] = ("Alpha", ""),
            ["p-empty"] = ("Empty", "/work/empty"),
        };
        private readonly Dictionary<string, string> membership = new(StringComparer.Ordinal) { ["mine"] = "p-alpha", ["a2"] = "p-alpha" };
        private readonly List<Step> history = [];
        private readonly Dictionary<string, Wire.ProjectMutationResponse> undone = new(StringComparer.Ordinal);
        private int next;
        public bool Older { get; init; }
        public long Revision { get; private set; } = 3;
        public string[]? RefuseUndo { get; set; }
        public List<Wire.UndoProjectActionRequest> Undos { get; } = [];

        public Wire.ProjectSnapshot Snapshot()
        {
            var s = new Wire.ProjectSnapshot { Revision = Revision };
            foreach (var (id, p) in projects.OrderBy(p => p.Key, StringComparer.Ordinal))
                s.Projects.Add(new Wire.ProjectSummary { Id = id, Name = p.Name, DefaultDir = p.Dir, MemberCount = membership.Values.Count(v => v == id) });
            foreach (var (c, p) in membership.OrderBy(m => m.Key, StringComparer.Ordinal))
                s.Memberships.Add(new Wire.ProjectMembership { ConversationId = c, ProjectId = p });
            if (history.LastOrDefault() is { } top)
                s.NextUndo = new Wire.ProjectUndoStep { ActionId = top.ActionId, Kind = "action", Label = top.Label, Seq = history.Count };
            return s;
        }

        private void Place(string chat, string? project)
        {
            if (string.IsNullOrEmpty(project)) membership.Remove(chat);
            else membership[chat] = project;
        }

        /// <summary>Another client's move: it becomes the newest shared action.</summary>
        public void ExternalMove(string chat, string? project)
        {
            var from = membership.GetValueOrDefault(chat);
            Place(chat, project);
            Revision++;
            history.Add(new("ext" + ++next, "Undo external move", () => Place(chat, from)));
        }

        public Wire.ProjectMutationResponse Mutate(Wire.ProjectMutationRequest r)
        {
            if (r.ExpectedRevision != Revision) throw new RpcException(new(StatusCode.Aborted, "stale"));
            string label;
            Action inverse;
            switch (r.ChangeCase)
            {
                case Wire.ProjectMutationRequest.ChangeOneofCase.Rename:
                    var id = r.Rename.ProjectId;
                    var old = projects[id];
                    projects[id] = old with { Name = r.Rename.Name };
                    label = $"Undo rename “{old.Name}”";
                    inverse = () => projects[id] = projects[id] with { Name = old.Name };
                    break;
                case Wire.ProjectMutationRequest.ChangeOneofCase.Delete:
                    var gid = r.Delete.ProjectId;
                    var gone = projects[gid];
                    var members = membership.Where(m => m.Value == gid).Select(m => m.Key).ToArray();
                    projects.Remove(gid);
                    foreach (var m in members) membership.Remove(m);
                    label = $"Undo delete “{gone.Name}”";
                    inverse = () => { projects[gid] = gone; foreach (var m in members) membership[m] = gid; };
                    break;
                case Wire.ProjectMutationRequest.ChangeOneofCase.Move:
                    var chat = r.Move.ConversationId;
                    var from = membership.GetValueOrDefault(chat);
                    Place(chat, r.Move.ProjectId);
                    label = "Undo move chat";
                    inverse = () => Place(chat, from);
                    break;
                default:
                    throw new RpcException(new(StatusCode.InvalidArgument, "unsupported"));
            }
            Revision++;
            history.Add(new(r.ActionId, label, inverse));
            return new() { Result = new() { ActionId = r.ActionId, Kind = "action", Label = label, Revision = Revision }, Snapshot = Snapshot() };
        }

        public Wire.ProjectMutationResponse Undo(Wire.UndoProjectActionRequest r)
        {
            Undos.Add(r.Clone());
            if (undone.TryGetValue(r.ActionId, out var replay)) return replay.Clone();
            if (history.LastOrDefault() is not { } top || top.ActionId != r.TargetActionId)
                throw new RpcException(new(StatusCode.FailedPrecondition, "not newest"));
            if (RefuseUndo is { } reasons)
            {
                RefuseUndo = null;
                return new() { Snapshot = Snapshot(), UndoConflictReasons = { reasons } };
            }
            history.RemoveAt(history.Count - 1);
            top.Inverse();
            Revision++;
            return undone[r.ActionId] = new()
            {
                Result = new() { ActionId = r.ActionId, Kind = "undo", Revision = Revision, UndoneActionId = top.ActionId },
                Snapshot = Snapshot(),
            };
        }
    }

    private sealed class Session(Store store) : IAgentSession, IProjectSession, ITurnSession, IChatArchiveSession
    {
        private readonly Dictionary<string, bool> archived = new(StringComparer.Ordinal);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Sent { get; } = [];
        public List<(string Id, bool Archived)> Archives { get; } = [];
        public string? PinnedConversation => "mine";

        private async Task<T> Call<T>(Func<T> apply)
        {
            await Task.Yield();
            if (store.Older) throw new RpcException(new(StatusCode.Unimplemented, ""));
            return apply();
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>(
        [
            new("mine", "Mine", "/work/repo-a", "", Now, Archived: archived.GetValueOrDefault("mine")),
            new("a2", "Filed two", "/work/repo-b", "", Now.AddMinutes(-1), Archived: archived.GetValueOrDefault("a2")),
            new("loose", "Loose chat", "/work/repo-b", "", Now.AddMinutes(-2), Archived: archived.GetValueOrDefault("loose")),
        ]);
        public Task<Wire.ProjectSnapshot> GetProjectSnapshotAsync(CancellationToken token) => Call(store.Snapshot);
        public Task<Wire.ProjectMutationResponse> MutateProjectsAsync(Wire.ProjectMutationRequest request, CancellationToken token) =>
            Call(() => store.Mutate(request));
        public Task<Wire.ProjectMutationResponse> UndoProjectActionAsync(Wire.UndoProjectActionRequest request, CancellationToken token) =>
            Call(() => store.Undo(request));
        public Task<Wire.CreateProjectChatResponse> CreateProjectChatAsync(Wire.CreateProjectChatRequest request, CancellationToken token) =>
            throw new NotSupportedException();

        public Task<bool> SetChatArchivedAsync(string id, bool value, CancellationToken token)
        {
            Archives.Add((id, value));
            archived[id] = value;
            return Task.FromResult(true);
        }

        public async IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text, [EnumeratorCancellation] CancellationToken token)
        {
            Sent.Add(text);
            Started.TrySetResult();
            yield return new() { TokenDelta = new() { Content = "partial " + text } };
            await Finish.Task.WaitAsync(token);
            yield return new() { FinalResponse = new() { Output = "done " + text } };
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
