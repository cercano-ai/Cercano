using System.Security.Cryptography;
using System.Text;

namespace Cercano.Desktop;

public sealed record SidebarEntry(string Label, ChatSummary? Chat, bool Pinned, WorkspaceViewModel Model)
{
    public string? ProjectKey { get; init; }
    public bool Collapsed { get; init; }
    public bool Header => Chat == null && !Paging;
    public bool IsChat => Chat != null;
    public bool Paging { get; init; }
    public bool ShowFewer { get; init; }
    internal string? PagingProject { get; init; } // null is Recents; "" is the No project group.
    public string PagingAction => $"{Label} in {(PagingProject == null ? "Recents" : PagingProject.Length == 0 ? "No project" : PagingProject)}";
    internal void ChangePage() => Model.ChangeSidebarPage(PagingProject, ShowFewer);
    public bool ProjectHeader => ProjectKey != null;
    public bool ArchiveHeader { get; init; }
    public bool FoldableHeader => ProjectHeader || ArchiveHeader;
    public bool CanToggleFold => !ArchiveHeader || Model.Query.Length == 0;
    public bool SectionHeader => Header && !FoldableHeader;
    public string ProjectChevron => Collapsed ? "›" : "⌄";
    public string ProjectLabel => $"{(Collapsed ? "›  " : "⌄  ")}{Label}";
    public string FoldAction => CanToggleFold ? $"{(Collapsed ? "Expand" : "Collapse")} {Label}" : Label;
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
    public bool Archived => Chat?.Archived == true;
    public string ArchiveAction => Archived ? "Restore chat" : "Archive chat";
    public Task ToggleArchive() => Chat is { } chat
        ? Model.SetChatArchivedAsync(chat, !chat.Archived) : Task.CompletedTask;
    internal bool HasProjectCopy { get; init; } // Prefer the folder copy when scrolling, not when styling.
    public bool Selected => Chat != null && Model.Selected is { } chat && chat.Id == Chat.Id;
    public void Open() { if (Chat != null) Model.OpenChat(Chat); }
    public void TogglePin() { if (Chat != null) Model.TogglePin(Chat); }
    public void ToggleFold()
    {
        if (ArchiveHeader) Model.ToggleArchivedSection();
        else if (ProjectKey is { } project) Model.ToggleProject(project);
    }
}

public sealed partial class WorkspaceViewModel
{
    // Project folders start folded. Explicit unfolds are persisted per agent scope; projects
    // transiently unfolded for the active chat this window session never rewrite the saved choice.
    private readonly HashSet<string> expandedProjects = new(StringComparer.Ordinal);
    private readonly HashSet<string> revealedProjects = new(StringComparer.Ordinal);
    private const int ProjectLimit = 10;
    private const int RecentsLimit = 8;
    private const int PageSize = 10;
    private readonly Dictionary<string, int> projectExtras = new(StringComparer.Ordinal);
    private int recentsExtra;
    private bool archivedCollapsed = true;
    private ChatNavigation? navigation;
    private string scope = "";
    private ChatNavigationSnapshot state = new([], []);

    public async Task ConfigureNavigationAsync(string identity, ChatNavigation? preferences = null)
    {
        var nextScope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        if (scope != nextScope)
        {
            projectExtras.Clear();
            recentsExtra = 0;
            archivedCollapsed = true;
            expandedProjects.Clear(); // Another identity's unfolds never carry over, even if loading fails.
            scope = nextScope;
        }
        try
        {
            navigation = preferences ?? await Task.Run(() => new ChatNavigation());
            state = navigation.Get(scope);
            expandedProjects.Clear();
            expandedProjects.UnionWith(state.ExpandedProjects);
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
            var matches = Chats.ToArray();
            var visible = matches.Where(c => !c.Archived).ToDictionary(c => c.Id);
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
            var cutoff = DateTimeOffset.UtcNow.AddDays(-30);
            var projects = visible.Values.GroupBy(c => c.Project).Select(project =>
            {
                // OrderBy is stable: equal activity (including unknowns) keeps inventory order.
                var ordered = project.OrderByDescending(c => c.LastActivity).ToArray();
                var collapsed = !searching && ProjectFolded(project.Key);
                var extra = projectExtras.GetValueOrDefault(project.Key);
                var shown = collapsed ? [] : searching ? ordered : ProjectPage(ordered, cutoff, extra);
                return (project.Key, Collapsed: collapsed, Shown: shown, Total: ordered.Length, Extra: extra);
            }).ToArray();
            if (!searching)
            {
                var projectCopies = projects.SelectMany(p => p.Shown).Select(c => c.Id).ToHashSet();
                var recent = state.Recents.Where(visible.ContainsKey).ToArray();
                var count = Math.Min(recent.Length, RecentsLimit + recentsExtra);
                if (count != 0) yield return new("RECENTS", null, false, this);
                foreach (var id in recent.Take(count))
                    yield return Entry(visible[id]) with { HasProjectCopy = projectCopies.Contains(id) };
                foreach (var control in PagingRows(null, recent.Length - count, recentsExtra)) yield return control;
            }
            // Search reveals all matches without changing folds or paging state.
            foreach (var project in projects)
            {
                yield return new(project.Key.Length == 0 ? "No project" : project.Key, null, false, this)
                {
                    ProjectKey = project.Key,
                    Collapsed = project.Collapsed
                };
                if (project.Collapsed) continue;
                foreach (var chat in project.Shown) yield return Entry(chat);
                if (!searching)
                    foreach (var control in PagingRows(project.Key, project.Total - project.Shown.Length, project.Extra))
                        yield return control;
            }
            var archived = matches.Where(c => c.Archived).OrderByDescending(c => c.LastActivity).ToArray();
            if (archived.Length == 0) yield break;
            // Search reveals matching archived chats without changing the ordinary fold.
            var foldArchive = !searching && archivedCollapsed;
            yield return new("Archived", null, false, this) { ArchiveHeader = true, Collapsed = foldArchive };
            if (!foldArchive)
                foreach (var chat in archived) yield return Entry(chat, state.Pins.Contains(chat.Id));
        }
    }

    internal void ToggleArchivedSection()
    {
        if (Query.Length != 0) return;
        archivedCollapsed = !archivedCollapsed;
        Changed(nameof(Sidebar));
    }

    private ChatSummary[] ProjectPage(ChatSummary[] ordered, DateTimeOffset cutoff, int extra)
    {
        // Unknown dates fill spare slots after recent chats; only known old dates are excluded.
        var page = ordered.Where(c => c.LastActivity == null || c.LastActivity >= cutoff)
            .Take(ProjectLimit).ToList();
        // An active chat outside the first page takes one slot, not an eleventh row.
        if (Selected is { } selected && Array.Find(ordered, c => c.Id == selected.Id) is { } active && !page.Contains(active))
        {
            if (page.Count == ProjectLimit) page[^1] = active;
            else page.Add(active);
        }
        if (extra == 0) return page.ToArray();

        // Expand from the hidden rows, not a prefix that could displace already-visible unknowns.
        var expanded = page.Concat(ordered.Except(page).Take(extra)).ToHashSet();
        return ordered.Where(expanded.Contains).ToArray();
    }

    private IEnumerable<SidebarEntry> PagingRows(string? project, int hidden, int extra)
    {
        if (hidden > 0)
            yield return new($"Show {Math.Min(PageSize, hidden)} more · {hidden} hidden", null, false, this)
                { Paging = true, PagingProject = project };
        if (extra > 0)
            yield return new("Show fewer", null, false, this)
                { Paging = true, ShowFewer = true, PagingProject = project };
    }

    internal void ChangeSidebarPage(string? project, bool fewer)
    {
        if (Query.Length != 0 || (project != null && ProjectFolded(project))) return;
        if (project == null) recentsExtra = fewer ? 0 : recentsExtra + PageSize;
        else if (fewer) projectExtras.Remove(project);
        else projectExtras[project] = projectExtras.GetValueOrDefault(project) + PageSize;
        Changed(nameof(Sidebar));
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
        !expandedProjects.Contains(project) && !revealedProjects.Contains(project);

    // An explicit fold or unfold replaces any reveal and is saved with the other sidebar
    // preferences; without a store it still applies for this window.
    internal void ToggleProject(string project)
    {
        var fold = !ProjectFolded(project);
        revealedProjects.Remove(project);
        if (fold) expandedProjects.Remove(project);
        else expandedProjects.Add(project);
        if (navigation != null)
            try { navigation.SetProjectExpanded(scope, project, !fold); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Status = "Could not save project folds.";
            }
        Changed(nameof(Sidebar));
    }

    internal void OpenChat(ChatSummary chat)
    {
        SelectChat(history.FirstOrDefault(c => c.Id == chat.Id) ?? chat, sidebar: true);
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
