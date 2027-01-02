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
    internal string? PagingProject { get; init; } // null is Recents; otherwise the group key ("" is the No project folder group).
    internal string? PagingGroupName { get; init; }
    public string PagingAction => $"{Label} in {(PagingProject == null ? "Recents" : PagingGroupName ?? (PagingProject.Length == 0 ? "No project" : PagingProject))}";
    /// <summary>A named-project group (agent membership), or Unfiled. False for folder groups.</summary>
    public bool NamedGroup { get; init; }
    /// <summary>The agent project ID of a named group header; null for Unfiled and folder groups.</summary>
    public string? ProjectId { get; init; }
    public bool UnfiledGroup => NamedGroup && ProjectId == null && ProjectKey != null;
    /// <summary>For a chat row: its agent project, or null when Unfiled or projects are unsupported.</summary>
    public string? ChatProjectId => Chat is { } chat && Model.NamedProjects ? Model.Projects.ProjectOf(chat.Id) : null;
    internal void ChangePage() => Model.ChangeSidebarPage(PagingProject, ShowFewer);
    public bool ProjectHeader => ProjectKey != null;
    public bool ArchiveHeader { get; init; }
    public bool FoldableHeader => ProjectHeader || ArchiveHeader;
    public bool CanToggleFold => !ArchiveHeader || Model.Query.Length == 0;
    public bool SectionHeader => Header && !FoldableHeader;
    /// <summary>The PROJECTS section label; it carries the New project and Organize projects icon actions.</summary>
    public bool ProjectsSection { get; init; }
    /// <summary>The top-level section a PINNED, RECENTS or PROJECTS label folds; Collapsed is its fold.</summary>
    public SidebarSection? Section { get; init; }
    public bool CanToggleSection => Model.Query.Length == 0; // search shows every match
    private string SectionName => Label.Length == 0 ? Label : Label[0] + Label[1..].ToLowerInvariant();
    public string SectionGlyph => Collapsed ? "▸" : "▾";
    public string SectionFoldState => $"{SectionName} {(Collapsed ? "collapsed" : "expanded")}";
    public string SectionFoldAction => $"{(Collapsed ? "Expand" : "Collapse")} {SectionName}";
    public string ProjectChevron => Collapsed ? "›" : "⌄";
    public string ProjectLabel => $"{(Collapsed ? "›  " : "⌄  ")}{Label}";
    public string FoldAction => CanToggleFold ? $"{(Collapsed ? "Expand" : "Collapse")} {Label}" : Label;
    // Project rows: folder name is primary, the abbreviated path is muted secondary text.
    public string ProjectHeading => $"{ProjectChevron}  {ProjectName}";
    public string ProjectName => !NamedGroup && ProjectKey is { Length: > 0 } key && Path.GetFileName(key.TrimEnd('/', '\\')) is { Length: > 0 } name
        ? name : Label;
    public string? ProjectPath
    {
        get
        {
            // Named groups are not folders: their key is an identity, never a path to show.
            if (NamedGroup || ProjectKey is not { Length: > 0 } key || key == ProjectName) return null;
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return home.Length != 0 && key.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                ? "~" + key[home.Length..] : key;
        }
    }
    public bool HasProjectPath => ProjectPath != null;
    public string? Recap => WorkspaceViewModel.DisplayRecap(Chat);
    public bool HasRecap => Recap != null;
    public string PinName => Pinned ? "Unpin chat" : "Pin chat";
    public bool Archived => Chat?.Archived == true;
    public string ArchiveAction => Archived ? "Restore chat" : "Archive chat";
    public Task ToggleArchive() => Chat is { } chat
        ? Model.SetChatArchivedAsync(chat, !chat.Archived) : Task.CompletedTask;
    internal bool HasProjectCopy { get; init; } // Prefer the folder copy when scrolling, not when styling.
    public bool Selected => Chat != null && Model.Selected is { } chat && chat.Id == Chat.Id;
    /// <summary>"Project · request type" for a row of the Needs input section; null in the chat list.</summary>
    public string? WaitingDetail { get; init; }
    public bool Waiting => WaitingDetail != null;
    /// <summary>A chat row whose input alerts are muted; it offers Unmute where a waiting row offers Mute.</summary>
    public bool Muted { get; init; }
    public string OpenName => Waiting ? $"{Label}, needs input, {WaitingDetail}" : Label;
    // Selected is read live and never notifies. Recording it makes a selection change an unequal entry.
    internal bool ListedAsSelected { get; init; }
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
        var previousScope = scope;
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
            revealedKey = null;
            // A chat already active when folds arrive stays visible.
            if (Selected is { } active && !state.Pins.Contains(active.Id) && !NeedsInput(active.Id)) revealedProjects.Add(revealedKey = SidebarGroupKey(active));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            navigation = null;
            state = new([], []);
            Status = "Cannot read pins and recent chats.";
        }
        try { RestoreMutes(previousScope); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status = "Cannot read muted chats.";
        }
        Changed(nameof(Sidebar));
    }

    public IEnumerable<SidebarEntry> Sidebar
    {
        get
        {
            var matches = Chats.Where(c => !NeedsInput(c.Id)).ToArray(); // those are in WaitingChats
            var visible = matches.Where(c => !c.Archived).ToDictionary(c => c.Id);
            SidebarEntry Entry(ChatSummary chat, bool pinned = false) =>
                new(string.IsNullOrWhiteSpace(chat.Title) ? "Untitled chat" : chat.Title, chat, pinned, this) { Muted = muted.ContainsKey(chat.Id) };
            var pins = state.Pins.Where(visible.ContainsKey).ToArray();
            var foldPins = SectionFolded(SidebarSection.Pinned);
            if (pins.Length != 0)
                yield return new("PINNED", null, false, this) { Section = SidebarSection.Pinned, Collapsed = foldPins };
            foreach (var id in pins)
            {
                if (!foldPins) yield return Entry(visible[id], true);
                visible.Remove(id); // a folded pin still has no second copy below
            }
            var searching = Query.Length != 0;
            var cutoff = DateTimeOffset.UtcNow.AddDays(-30);
            var projects = SidebarGroups(visible.Values, searching).Select(group =>
            {
                // OrderBy is stable: equal activity (including unknowns) keeps inventory order.
                var ordered = group.Chats.OrderByDescending(c => c.LastActivity).ToArray();
                var collapsed = !searching && ProjectFolded(group.Key);
                var extra = projectExtras.GetValueOrDefault(group.Key);
                // Named projects are explicit filings: their first page is the newest eligible chats
                // regardless of age, so chats filed from older history never arrive auto-hidden.
                var shown = collapsed ? [] : searching ? ordered
                    : ProjectPage(ordered, group.ProjectId != null ? DateTimeOffset.MinValue : cutoff, extra);
                return (group.Key, group.Label, group.Named, group.ProjectId, Collapsed: collapsed, Shown: shown, Total: ordered.Length, Extra: extra);
            }).ToArray();
            var foldProjects = SectionFolded(SidebarSection.Projects);
            if (!searching)
            {
                // A folded PROJECTS section shows no copies, so scrolling falls back to the Recents row.
                var projectCopies = foldProjects ? [] : projects.SelectMany(p => p.Shown).Select(c => c.Id).ToHashSet();
                var recent = state.Recents.Where(visible.ContainsKey).ToArray();
                var count = Math.Min(recent.Length, RecentsLimit + recentsExtra);
                var foldRecents = SectionFolded(SidebarSection.Recents);
                if (count != 0)
                    yield return new("RECENTS", null, false, this) { Section = SidebarSection.Recents, Collapsed = foldRecents };
                if (!foldRecents)
                {
                    foreach (var id in recent.Take(count))
                        yield return Entry(visible[id]) with { HasProjectCopy = projectCopies.Contains(id) };
                    foreach (var control in PagingRows(null, recent.Length - count, recentsExtra)) yield return control;
                }
            }
            // PROJECTS is a section label like PINNED and RECENTS. It stays while project actions are
            // available so New project and Organize projects remain reachable with no groups.
            if (projects.Length != 0 || CanOrganizeProjects)
                yield return new("PROJECTS", null, false, this)
                    { ProjectsSection = true, Section = SidebarSection.Projects, Collapsed = foldProjects };
            // Search reveals all matches without changing folds or paging state.
            foreach (var project in projects)
            {
                if (foldProjects) break; // each group keeps its own fold for when the section reopens
                yield return new(project.Label, null, false, this)
                {
                    ProjectKey = project.Key,
                    Collapsed = project.Collapsed,
                    NamedGroup = project.Named,
                    ProjectId = project.ProjectId
                };
                if (project.Collapsed) continue;
                foreach (var chat in project.Shown) yield return Entry(chat);
                if (!searching)
                    foreach (var control in PagingRows(project.Key, project.Total - project.Shown.Length, project.Extra,
                                 project.Named ? project.Label : null))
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

    private IEnumerable<SidebarEntry> PagingRows(string? project, int hidden, int extra, string? groupName = null)
    {
        if (hidden > 0)
            yield return new($"Show {Math.Min(PageSize, hidden)} more · {hidden} hidden", null, false, this)
                { Paging = true, PagingProject = project, PagingGroupName = groupName };
        if (extra > 0)
            yield return new("Show fewer", null, false, this)
                { Paging = true, ShowFewer = true, PagingProject = project, PagingGroupName = groupName };
    }

    // Group keys share one fold/paging namespace with folder keys, so named keys carry a
    // prefix no folder key can have (folder keys are absolute paths or "" for No project).
    internal const string UnfiledGroupKey = "unfiled:";
    internal static string ProjectGroupKey(string projectId) => "project:" + projectId;

    /// <summary>True when the sidebar groups by agent membership; otherwise it keeps folder groups.</summary>
    public bool NamedProjects => projectSupport == ProjectSupport.Supported;

    /// <summary>The fold/paging key of the group that shows <paramref name="chat"/>.</summary>
    internal string SidebarGroupKey(ChatSummary chat) => !NamedProjects ? chat.Project
        : projectState.ProjectOf(chat.Id) is { } id ? ProjectGroupKey(id) : UnfiledGroupKey;

    private bool ProjectNameMatches(string chatId, string text) =>
        NamedProjects && projectState.ProjectOf(chatId) is { } id &&
        projectState.Projects.FirstOrDefault(p => p.Id == id)?.Name.Contains(text, StringComparison.OrdinalIgnoreCase) == true;

    private sealed record SidebarGroup(string Key, string Label, bool Named, string? ProjectId, IReadOnlyList<ChatSummary> Chats);

    private IEnumerable<SidebarGroup> SidebarGroups(IEnumerable<ChatSummary> chats, bool searching)
    {
        if (!NamedProjects)
        {
            // Unknown (snapshot not read yet) or older agents: the original folder grouping.
            foreach (var folder in chats.GroupBy(c => c.Project))
                yield return new(folder.Key, folder.Key.Length == 0 ? "No project" : folder.Key, false, null, folder.ToArray());
            yield break;
        }
        var members = chats.ToLookup(c => projectState.ProjectOf(c.Id) ?? "");
        // Projects by name, then identity, so renames reorder but never lose the fold.
        foreach (var project in projectState.Projects
                     .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Id, StringComparer.Ordinal))
        {
            var rows = members[project.Id].ToArray();
            // Empty projects stay visible, except while searching for something they don't match.
            if (searching && rows.Length == 0 && !project.Name.Contains(Query, StringComparison.OrdinalIgnoreCase)) continue;
            yield return new(ProjectGroupKey(project.Id), string.IsNullOrWhiteSpace(project.Name) ? "Untitled project" : project.Name,
                true, project.Id, rows);
        }
        var unfiled = members[""].ToArray();
        if (unfiled.Length != 0) yield return new(UnfiledGroupKey, "Unfiled", true, null, unfiled);
    }

    internal void ChangeSidebarPage(string? project, bool fewer)
    {
        if (Query.Length != 0 || (project != null && ProjectFolded(project)) ||
            SectionFolded(project == null ? SidebarSection.Recents : SidebarSection.Projects)) return;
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
        // A waiting chat is already visible above the list, so opening it leaves the folds alone.
        if (NeedsInput(chat.Id)) revealedKey = null;
        else if (!state.Pins.Contains(chat.Id)) revealedProjects.Add(revealedKey = SidebarGroupKey(chat));
        RevealSidebarChat?.Invoke(chat.Id);
    }

    // The group key the active chat was last revealed under. When the snapshot first arrives
    // (folder → named) or the chat is filed elsewhere, the reveal follows it once; an explicit
    // collapse of the same group still wins because the key is unchanged.
    private string? revealedKey;

    private void FollowSelectedGroup()
    {
        if (Selected is not { } chat || state.Pins.Contains(chat.Id) || NeedsInput(chat.Id) || revealedKey == null) return;
        var key = SidebarGroupKey(chat);
        if (key == revealedKey) return;
        revealedProjects.Add(revealedKey = key);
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
