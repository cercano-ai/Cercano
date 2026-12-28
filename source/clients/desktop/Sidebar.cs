using System.Security.Cryptography;
using System.Text;

namespace Cercano.Desktop;

public sealed record SidebarEntry(string Label, ChatSummary? Chat, bool Pinned, WorkspaceViewModel Model)
{
    public string? ProjectKey { get; init; }
    public bool Collapsed { get; init; }
    public bool Header => Chat == null;
    public bool ProjectHeader => ProjectKey != null;
    public bool SectionHeader => Header && !ProjectHeader;
    public string ProjectChevron => Collapsed ? "›" : "⌄";
    public string ProjectLabel => $"{(Collapsed ? "›  " : "⌄  ")}{Label}";
    public string ProjectAction => $"{(Collapsed ? "Expand" : "Collapse")} {Label}";
    // Project rows: folder name is primary, the abbreviated path is muted secondary text.
    public string ProjectHeading => $"{ProjectChevron}  {ProjectName}";
    public string ProjectName => ProjectKey is { Length: > 0 } key && Path.GetFileName(key.TrimEnd('/', '\\')) is { Length: > 0 } name
        ? name : Label;
    public string? ProjectPath
    {
        get
        {
            if (ProjectKey is not { Length: > 0 } key || key == ProjectName) return null;
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return home.Length != 0 && key.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                ? "~" + key[home.Length..] : key;
        }
    }
    public bool HasProjectPath => ProjectPath != null;
    public string? Recap => WorkspaceViewModel.DisplayRecap(Chat);
    public bool HasRecap => Recap != null;
    public string PinLabel => Pinned ? "Unpin" : "Pin";
    public string PinName => Pinned ? "Unpin chat" : "Pin chat";
    internal bool HasProjectCopy { get; init; }
    public bool Selected => !HasProjectCopy && Chat != null && Model.Selected is { } chat && chat.Id == Chat.Id;
    public void Open() { if (Chat != null) Model.OpenChat(Chat); }
    public void TogglePin() { if (Chat != null) Model.TogglePin(Chat); }
    public void ToggleProject() { if (ProjectKey is { } project) Model.ToggleProject(project); }
}

public sealed partial class WorkspaceViewModel
{
    // Explicit folds (persisted per agent scope) and projects transiently unfolded for the active
    // chat this window session; a reveal never rewrites the saved fold.
    private readonly HashSet<string> collapsedProjects = new(StringComparer.Ordinal);
    private readonly HashSet<string> revealedProjects = new(StringComparer.Ordinal);
    private ChatNavigation? navigation;
    private string scope = "";
    private ChatNavigationSnapshot state = new([], []);

    public async Task ConfigureNavigationAsync(string identity, ChatNavigation? preferences = null)
    {
        scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        try
        {
            navigation = preferences ?? await Task.Run(() => new ChatNavigation());
            state = navigation.Get(scope);
            collapsedProjects.Clear();
            collapsedProjects.UnionWith(state.CollapsedProjects);
            revealedProjects.Clear();
            // A chat already active when folds arrive stays visible.
            if (Selected is { } active && !state.Pins.Contains(active.Id)) revealedProjects.Add(active.Project);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            navigation = null;
            state = new([], []);
            Status = "Cannot read pins and recent chats.";
        }
        Changed(nameof(Sidebar));
    }

    public IEnumerable<SidebarEntry> Sidebar
    {
        get
        {
            var visible = Chats.ToDictionary(c => c.Id);
            SidebarEntry Entry(ChatSummary chat, bool pinned = false) =>
                new(string.IsNullOrWhiteSpace(chat.Title) ? "Untitled chat" : chat.Title, chat, pinned, this);
            var pins = state.Pins.Where(visible.ContainsKey).ToArray();
            if (pins.Length != 0) yield return new("PINNED", null, false, this);
            foreach (var id in pins)
            {
                yield return Entry(visible[id], true);
                visible.Remove(id);
            }
            var searching = Query.Length != 0;
            if (!searching)
            {
                var recent = state.Recents.Where(visible.ContainsKey).Take(8).ToArray();
                if (recent.Length != 0) yield return new("RECENTS", null, false, this);
                foreach (var id in recent)
                {
                    var chat = visible[id];
                    // Keep a single highlight on the project row, or on this copy if folded.
                    yield return Entry(chat) with { HasProjectCopy = !ProjectFolded(chat.Project) };
                }
            }
            // Search reveals matching project rows without resetting the window's folds.
            foreach (var project in visible.Values.GroupBy(c => c.Project))
            {
                var collapsed = !searching && ProjectFolded(project.Key);
                yield return new(project.Key.Length == 0 ? "No project" : project.Key, null, false, this)
                {
                    ProjectKey = project.Key,
                    Collapsed = collapsed
                };
                if (!collapsed)
                    foreach (var chat in project) yield return Entry(chat);
            }
        }
    }

    /// <summary>Window hook: scroll the active chat's sidebar row into view.</summary>
    internal Action<string>? RevealSidebarChat { get; set; }

    // Only an actual selection or resume reveals the chat: its project unfolds once, and
    // a later explicit collapse or a search keeps winning until the next selection.
    private void RevealSelected(ChatSummary chat)
    {
        if (!state.Pins.Contains(chat.Id)) revealedProjects.Add(chat.Project);
        RevealSidebarChat?.Invoke(chat.Id);
    }

    private bool ProjectFolded(string project) =>
        collapsedProjects.Contains(project) && !revealedProjects.Contains(project);

    // An explicit fold or unfold replaces any reveal and is saved with the other sidebar
    // preferences; without a store it still applies for this window.
    internal void ToggleProject(string project)
    {
        var fold = !ProjectFolded(project);
        revealedProjects.Remove(project);
        if (fold) collapsedProjects.Add(project);
        else collapsedProjects.Remove(project);
        if (navigation != null)
            try { navigation.SetProjectCollapsed(scope, project, fold); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Status = "Could not save project folds.";
            }
        Changed(nameof(Sidebar));
    }

    internal void OpenChat(ChatSummary chat)
    {
        Selected = chat;
        SaveNavigation(n => n.RecordExplicitOpen(scope, chat.Id));
    }

    internal void TogglePin(ChatSummary chat) =>
        SaveNavigation(n => n.SetPinned(scope, chat.Id, !state.Pins.Contains(chat.Id)));

    private void SaveNavigation(Action<ChatNavigation> save)
    {
        if (navigation == null) { Status = "Navigation preferences unavailable."; return; }
        try
        {
            save(navigation);
            state = navigation.Get(scope);
            Changed(nameof(Sidebar));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = "Could not save pins and recent chats.";
        }
    }
}
