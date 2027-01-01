namespace Cercano.Desktop;

// Phase 5 items 2-4: the editable organizer review. Pure state; nothing here talks to the agent.
// Every candidate chat sits in exactly one place: a suggested group, Needs review, or Left unfiled.
// Model output is only a starting point: the user edits it, and only Apply submits the result.

/// <summary>What one analysis may consider. Archived chats and saved recaps are off unless chosen for that run.</summary>
public sealed record OrganizerScope(bool SuggestNew = true, bool MatchExisting = true, bool IncludeArchived = false, bool IncludeRecaps = false)
{
    /// <summary>At least one kind of destination must be allowed.</summary>
    public bool Valid => SuggestNew || MatchExisting;
}

/// <summary>Chats the model suggests filing in an existing project.</summary>
public sealed record OrganizerExistingSuggestion(string ProjectId, IReadOnlyList<string> ConversationIds);

/// <summary>Chats the model suggests filing in a new project named <see cref="Name"/>.</summary>
public sealed record OrganizerNewSuggestion(string Name, IReadOnlyList<string> ConversationIds);

/// <summary>One validated, review-only analysis from the agent. IDs are real conversation and project IDs.</summary>
public sealed record OrganizerSuggestions(
    long Revision,
    IReadOnlyList<OrganizerExistingSuggestion> Existing,
    IReadOnlyList<OrganizerNewSuggestion> New,
    IReadOnlyList<string> NeedsReview,
    bool Truncated = false,
    OrganizerApplyBinding? Binding = null)
{
    /// <summary>An answer the adapter could not map; <see cref="OrganizerReview.From"/> rejects it.</summary>
    public static OrganizerSuggestions Unusable { get; } = new(-1, [], [], []);
}

/// <summary>A chat the agent analyzed, as shown in the review (bounded title and folder base name).</summary>
public sealed record OrganizerCandidateInfo(string Title, string Folder, bool Archived);

/// <summary>
/// The agent-side review an Apply must name: its id, expiry and the review-local references for each
/// chat and project. Null for sessions that apply through a plain project batch.
/// </summary>
public sealed record OrganizerApplyBinding(
    string ReviewId,
    long Revision,
    DateTimeOffset ExpiresAt,
    IReadOnlyDictionary<string, string> ChatRefs,
    IReadOnlyDictionary<string, string> ProjectRefs,
    IReadOnlyDictionary<string, OrganizerCandidateInfo> Candidates);

public enum OrganizerGroupKind { Existing, New }

/// <summary>One destination in the review.</summary>
public sealed class OrganizerGroup
{
    internal OrganizerGroup(string key, OrganizerGroupKind kind, string? projectId, string name)
    {
        Key = key;
        Kind = kind;
        ProjectId = projectId;
        Name = name;
    }

    public string Key { get; }
    public OrganizerGroupKind Kind { get; }
    /// <summary>Set for existing projects; null for projects Apply would create.</summary>
    public string? ProjectId { get; }
    /// <summary>Editable for new projects; an existing project's name comes from the agent.</summary>
    public string Name { get; internal set; }
    /// <summary>Excluded groups keep their chats in the list, but Apply leaves them unfiled.</summary>
    public bool Included { get; internal set; } = true;
    public bool Expanded { get; set; }
    /// <summary>The name before an open inline rename, or null when no rename is open.</summary>
    internal string? RenameFrom { get; set; }
    internal List<string> Members { get; } = [];
    public IReadOnlyList<string> Chats => Members;
}

/// <summary>A destination a chat can be reassigned to.</summary>
public sealed record OrganizerDestination(string Label, string? GroupKey, string? ProjectId, OrganizerPlace Place);

public enum OrganizerPlace { Group, ExistingProject, NeedsReview, Unfiled }

/// <summary>What Apply would do. Counts only cover chats in this review.</summary>
public sealed record OrganizerSummary(
    IReadOnlyList<string> ProjectsToCreate,
    IReadOnlyList<(string Name, int Chats, bool New)> Destinations,
    int ChatsToMove,
    int NeedsReview,
    int Excluded,
    int LeftUnfiled,
    IReadOnlyList<string> Problems)
{
    public bool CanApply => Problems.Count == 0 && ChatsToMove > 0;
}

public sealed class OrganizerReview
{
    private readonly List<OrganizerGroup> groups = [];
    private readonly List<string> review = [];
    private readonly List<string> unfiled = [];
    private readonly Dictionary<string, ChatSummary> chats;
    private IReadOnlyList<ProjectInfo> projects;
    private int nextKey;

    private OrganizerReview(long revision, OrganizerScope scope, IReadOnlyList<ProjectInfo> projects, Dictionary<string, ChatSummary> chats)
    {
        Revision = revision;
        Scope = scope;
        this.projects = projects;
        this.chats = chats;
    }

    /// <summary>The project revision the suggestions were made against. Apply is rejected if it changed.</summary>
    public long Revision { get; private set; }
    public OrganizerScope Scope { get; }
    public bool Truncated { get; private init; }
    /// <summary>The agent review Apply submits against, or null for a plain project batch.</summary>
    public OrganizerApplyBinding? Binding { get; private init; }
    /// <summary>The agent-side review has expired; Apply needs a fresh analysis.</summary>
    public bool Expired(DateTimeOffset now) => Binding is { } b && b.ExpiresAt <= now;
    /// <summary>
    /// The agent applies a review only against the project state it analyzed. Once projects change or
    /// the review expires, edits stay visible but Apply needs a fresh analysis.
    /// </summary>
    public bool NeedsAnalysis => expired || changed || (Binding is { } b && b.Revision != Revision);
    private bool expired, changed;
    public bool ExpiredByAgent => expired;
    /// <summary>The agent refused this review: expired or unknown, or a chat in it changed.</summary>
    internal void RequireAnalysis(bool expiredReview)
    {
        if (expiredReview) expired = true;
        else changed = true;
    }

    /// <summary>
    /// Whether chats can move to this existing project: the run allowed matching existing projects and,
    /// for a bound review, the agent gave the project a reference.
    /// </summary>
    public bool CanTarget(string projectId) =>
        Scope.MatchExisting && (Binding == null || Binding.ProjectRefs.ContainsKey(projectId));
    /// <summary>Chats dropped by the last refresh because they were filed elsewhere or disappeared.</summary>
    public int DroppedByRefresh { get; private set; }

    public IReadOnlyList<OrganizerGroup> Groups => groups;
    public IEnumerable<OrganizerGroup> ExistingGroups => groups.Where(g => g.Kind == OrganizerGroupKind.Existing);
    public IEnumerable<OrganizerGroup> NewGroups => groups.Where(g => g.Kind == OrganizerGroupKind.New);
    public IReadOnlyList<string> NeedsReview => review;
    public IReadOnlyList<string> LeftUnfiled => unfiled;
    public IReadOnlyList<ProjectInfo> Projects => projects;
    /// <summary>Existing projects holding no suggested chats, by name. For display only: they are not groups, so they never reach counts or Apply.</summary>
    public IEnumerable<ProjectInfo> ProjectsWithoutSuggestions => projects.Where(p => groups.All(g => g.ProjectId != p.Id))
        .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Id, StringComparer.Ordinal);

    public ChatSummary? Chat(string id) => chats.GetValueOrDefault(id);
    public string Title(string id) => chats.TryGetValue(id, out var c) && !string.IsNullOrWhiteSpace(c.Title) ? c.Title : "Untitled chat";
    public OrganizerGroup? Group(string key) => groups.FirstOrDefault(g => g.Key == key);
    public IEnumerable<string> AllChats => groups.SelectMany(g => g.Members).Concat(review).Concat(unfiled);

    /// <summary>
    /// Builds a review from agent suggestions against the current snapshot. Returns null when the
    /// suggestions are malformed (duplicate chats, unknown projects, kinds the scope did not allow).
    /// Chats that are already filed, or unknown to this client, are dropped as no longer eligible.
    /// </summary>
    public static OrganizerReview? From(OrganizerSuggestions suggestions, OrganizerScope scope, ProjectState state, IReadOnlyList<ChatSummary> history)
    {
        if (suggestions.Revision < 0) return null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var all = suggestions.Existing.SelectMany(g => g.ConversationIds)
            .Concat(suggestions.New.SelectMany(g => g.ConversationIds)).Concat(suggestions.NeedsReview);
        foreach (var id in all)
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) return null;
        if (!scope.MatchExisting && suggestions.Existing.Count != 0) return null;
        if (!scope.SuggestNew && suggestions.New.Count != 0) return null;
        if (suggestions.New.Any(g => string.IsNullOrWhiteSpace(g.Name))) return null;
        var byId = new Dictionary<string, ChatSummary>(StringComparer.Ordinal);
        foreach (var c in history) byId.TryAdd(c.Id, c);
        if (suggestions.Binding is { } binding)
        {
            // Every suggested chat must have a reference Apply can name.
            if (string.IsNullOrWhiteSpace(binding.ReviewId) || seen.Any(id => !binding.ChatRefs.ContainsKey(id)) ||
                suggestions.Existing.Any(g => !binding.ProjectRefs.ContainsKey(g.ProjectId))) return null;
            // The agent analyzes whole history; chats this client has not listed yet use the agent's metadata.
            foreach (var (id, info) in binding.Candidates)
                byId.TryAdd(id, new ChatSummary(id, info.Title, info.Folder, "", Archived: info.Archived));
        }
        var r = new OrganizerReview(suggestions.Revision, scope, state.Projects, byId)
        {
            Truncated = suggestions.Truncated, Binding = suggestions.Binding,
        };
        bool Eligible(string id) => byId.TryGetValue(id, out var c) && state.ProjectOf(id) == null && (scope.IncludeArchived || !c.Archived);
        foreach (var s in suggestions.Existing)
        {
            var members = s.ConversationIds.Where(Eligible).ToList();
            if (state.Projects.FirstOrDefault(p => p.Id == s.ProjectId) is not { } project)
            {
                // The project vanished since analysis: let the user decide.
                r.review.AddRange(members);
                continue;
            }
            if (members.Count == 0) continue;
            var group = r.Group(r.ExistingKey(project.Id)) ?? r.AddGroup(OrganizerGroupKind.Existing, project.Id, project.Name);
            group.Members.AddRange(members);
        }
        foreach (var s in suggestions.New)
        {
            var members = s.ConversationIds.Where(Eligible).ToList();
            if (members.Count == 0) continue;
            var name = Clean(s.Name);
            // Same name twice (after consolidation this should not happen): keep one group.
            var group = r.NewGroups.FirstOrDefault(g => SameName(g.Name, name)) ?? r.AddGroup(OrganizerGroupKind.New, null, name);
            group.Members.AddRange(members);
        }
        r.review.AddRange(suggestions.NeedsReview.Where(Eligible));
        return r;
    }

    private string ExistingKey(string projectId) => "existing:" + projectId;

    private OrganizerGroup AddGroup(OrganizerGroupKind kind, string? projectId, string name)
    {
        var key = kind == OrganizerGroupKind.Existing ? ExistingKey(projectId!) : "new:" + ++nextKey;
        var group = new OrganizerGroup(key, kind, projectId, name);
        // Existing groups first (in project order), then new groups in creation order.
        if (kind == OrganizerGroupKind.Existing) groups.Insert(groups.Count(g => g.Kind == OrganizerGroupKind.Existing), group);
        else groups.Add(group);
        return group;
    }

    internal static string Clean(string name) => string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    internal static bool SameName(string a, string b) => string.Equals(Clean(a), Clean(b), StringComparison.CurrentCultureIgnoreCase);

    // ---- edits ----

    /// <summary>Renames a suggested new project. Existing projects are renamed from the sidebar, not here.</summary>
    public bool Rename(string groupKey, string name)
    {
        if (Group(groupKey) is not { Kind: OrganizerGroupKind.New } group) return false;
        group.Name = name;
        return true;
    }

    public bool SetIncluded(string groupKey, bool included)
    {
        if (Group(groupKey) is not { } group) return false;
        group.Included = included;
        return true;
    }

    /// <summary>
    /// Moves every suggested chat of <paramref name="sourceKey"/> to another group or existing project and removes
    /// the source group. Returns the target, or null when nothing changed.
    /// </summary>
    public OrganizerGroup? MoveAll(string sourceKey, OrganizerDestination to)
    {
        if (Group(sourceKey) is not { Members.Count: > 0 } source || Target(to, sourceKey) is not { } target) return null;
        // Excluded chats stay excluded unless they join a group that is included.
        target.Included = source.Included || (target.Members.Count != 0 && target.Included);
        target.Members.AddRange(source.Members);
        groups.Remove(source);
        return target;
    }

    /// <summary>Every project, suggested or existing, that all chats of <paramref name="groupKey"/> could move to.</summary>
    public IReadOnlyList<OrganizerDestination> GroupDestinations(string groupKey) => ProjectDestinations(groupKey);

    private List<OrganizerDestination> ProjectDestinations(string? current)
    {
        var list = new List<OrganizerDestination>();
        foreach (var g in groups.Where(g => g.Key != current))
            list.Add(new(g.Kind == OrganizerGroupKind.New ? $"{DisplayName(g)} (new)" : g.Name, g.Key, g.ProjectId, OrganizerPlace.Group));
        // Any existing project may be chosen by hand, even one the model did not suggest.
        foreach (var p in ProjectsWithoutSuggestions.Where(p => CanTarget(p.Id)))
            list.Add(new(p.Name, null, p.Id, OrganizerPlace.ExistingProject));
        return list;
    }

    // The group a destination names, or null when it is unavailable or is where the chats already are.
    // An existing project becomes a group only here, when chats actually move to it.
    private OrganizerGroup? Target(OrganizerDestination to, string from)
    {
        if (to.Place == OrganizerPlace.Group) return Group(to.GroupKey ?? "") is { } group && group.Key != from ? group : null;
        if (to.Place != OrganizerPlace.ExistingProject || projects.FirstOrDefault(p => p.Id == to.ProjectId) is not { } project ||
            !CanTarget(project.Id) || ExistingKey(project.Id) == from) return null;
        return Group(ExistingKey(project.Id)) ?? AddGroup(OrganizerGroupKind.Existing, project.Id, project.Name);
    }

    /// <summary>Every place <paramref name="chatId"/> could go other than where it is now.</summary>
    public IReadOnlyList<OrganizerDestination> Destinations(string chatId)
    {
        var current = PlaceOf(chatId);
        var list = ProjectDestinations(current);
        if (current != NeedsReviewKey) list.Add(new("Needs review", null, null, OrganizerPlace.NeedsReview));
        if (current != UnfiledKey) list.Add(new("Leave unfiled", null, null, OrganizerPlace.Unfiled));
        return list;
    }

    internal const string NeedsReviewKey = "review";
    internal const string UnfiledKey = "unfiled";

    /// <summary>The group key holding the chat, or <see cref="NeedsReviewKey"/>/<see cref="UnfiledKey"/>.</summary>
    public string? PlaceOf(string chatId) =>
        groups.FirstOrDefault(g => g.Members.Contains(chatId))?.Key ??
        (review.Contains(chatId) ? NeedsReviewKey : unfiled.Contains(chatId) ? UnfiledKey : null);

    public bool Move(string chatId, OrganizerDestination to)
    {
        if (PlaceOf(chatId) is not { } from) return false;
        OrganizerGroup? target = null;
        switch (to.Place)
        {
            case OrganizerPlace.Group or OrganizerPlace.ExistingProject:
                if ((target = Target(to, from)) == null) return false;
                break;
            case OrganizerPlace.NeedsReview when from == NeedsReviewKey:
            case OrganizerPlace.Unfiled when from == UnfiledKey:
                return false;
        }
        Remove(chatId, from);
        if (target != null)
        {
            target.Members.Add(chatId);
            target.Included = true;
        }
        else if (to.Place == OrganizerPlace.NeedsReview) review.Add(chatId);
        else unfiled.Add(chatId);
        return true;
    }

    /// <summary>A chat waiting in Needs review can start a new project, if this run allowed new projects (the agent refuses them otherwise).</summary>
    public bool CanCreateProject(string chatId) => Scope.SuggestNew && review.Contains(chatId);

    /// <summary>Why <paramref name="name"/> cannot name another new project in this review, or null when it can.</summary>
    public string? NewNameProblem(string name)
    {
        if (Clean(name).Length == 0) return "Enter a project name.";
        if (NameProblem(name) is { } problem) return problem;
        // Includes excluded groups: including one again must not surface a duplicate.
        return NewGroups.Any(g => SameName(g.Name, name))
            ? $"A new project named “{Clean(name)}” is already in this review. Move the chat there or choose another name." : null;
    }

    /// <summary>Adds an editable new project holding only <paramref name="chatId"/>, open so the chat shows. Changes nothing when the name or chat is not usable.</summary>
    public OrganizerGroup? CreateProject(string chatId, string name)
    {
        if (!CanCreateProject(chatId) || NewNameProblem(name) != null) return null;
        Remove(chatId, NeedsReviewKey);
        var group = AddGroup(OrganizerGroupKind.New, null, Clean(name));
        group.Members.Add(chatId);
        group.Expanded = true;
        return group;
    }

    private const int MaxNameLength = 120; // code points, as the agent counts them

    private string? NameProblem(string raw)
    {
        var name = Clean(raw);
        if (name.Length == 0) return "Name every new project.";
        if (name.EnumerateRunes().Count() > MaxNameLength) return $"Project names can have at most {MaxNameLength} characters.";
        if (name.Any(char.IsControl) || HasLoneSurrogate(name)) return "Project names cannot contain control or invalid characters.";
        var taken = projects.Where(p => SameName(p.Name, name)).ToList();
        return taken.Count == 0 ? null : $"A project named “{name}” already exists. " +
            (taken.Any(p => CanTarget(p.Id)) ? "Move the chats there or choose another name." : "Choose another name.");
    }

    private static bool HasLoneSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i])) continue;
            if (!char.IsSurrogatePair(text, i)) return true;
            i++; // the pair's second half
        }
        return false;
    }

    private void Remove(string chatId, string from)
    {
        if (from == NeedsReviewKey) review.Remove(chatId);
        else if (from == UnfiledKey) unfiled.Remove(chatId);
        else if (Group(from) is { } group)
        {
            group.Members.Remove(chatId);
            // A suggested new project left empty disappears; it would create nothing.
            if (group.Members.Count == 0) groups.Remove(group);
        }
    }

    public static string DisplayName(OrganizerGroup group) => string.IsNullOrWhiteSpace(group.Name) ? "Unnamed project" : Clean(group.Name);

    // ---- summary and apply ----

    public OrganizerSummary Summarize()
    {
        var problems = new List<string>();
        var included = groups.Where(g => g.Included && g.Members.Count != 0).ToList();
        var create = included.Where(g => g.Kind == OrganizerGroupKind.New).ToList();
        foreach (var g in create)
            if (NameProblem(g.Name) is { } problem) problems.Add(problem);
        foreach (var dup in create.Where(g => Clean(g.Name).Length != 0).GroupBy(g => Clean(g.Name), StringComparer.CurrentCultureIgnoreCase).Where(d => d.Count() > 1))
            problems.Add($"Two new projects are named “{dup.Key}”. Rename one, or move all chats from one to the other.");
        if (expired) problems.Add("This review expired. Go Back and analyze again to apply.");
        else if (NeedsAnalysis && Binding != null) problems.Add("Projects changed since this analysis. Go Back and analyze again to apply.");
        var excluded = groups.Where(g => !g.Included).Sum(g => g.Members.Count);
        var moves = included.Sum(g => g.Members.Count);
        return new(
            create.Select(DisplayName).ToArray(),
            included.Select(g => (DisplayName(g), g.Members.Count, g.Kind == OrganizerGroupKind.New)).ToArray(),
            moves, review.Count, excluded, review.Count + unfiled.Count + excluded,
            problems.Distinct().ToArray());
    }

    /// <summary>One batch: every created project and move in a single Undo step. Deterministic, so a retry is identical.</summary>
    public ProjectChange ToChange()
    {
        var included = groups.Where(g => g.Included && g.Members.Count != 0).ToList();
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        var created = new List<(string, string, string?)>();
        foreach (var g in included.Where(g => g.Kind == OrganizerGroupKind.New))
        {
            var key = "new-" + (created.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            keys[g.Key] = key;
            created.Add((key, Clean(g.Name), null));
        }
        var moves = included.SelectMany(g => g.Members.Select(chat =>
            (chat, g.Kind == OrganizerGroupKind.Existing ? g.ProjectId : null, g.Kind == OrganizerGroupKind.New ? keys[g.Key] : null)));
        return ProjectChange.Batch(created, moves.Select(m => (m.chat, m.Item2, m.Item3)));
    }

    /// <summary>
    /// The agent request for a bound review, using its review-local references; the same deterministic
    /// keys as <see cref="ToChange"/>. Null when unbound or a chat or project has no reference.
    /// </summary>
    internal global::Agent.ApplyOrganizerReviewRequest? ToApplyRequest()
    {
        if (Binding is not { } b) return null;
        var request = new global::Agent.ApplyOrganizerReviewRequest { ReviewId = b.ReviewId };
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        var included = groups.Where(g => g.Included && g.Members.Count != 0).ToList();
        foreach (var g in included.Where(g => g.Kind == OrganizerGroupKind.New))
        {
            var key = "new-" + (keys.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            keys[g.Key] = key;
            request.NewProjects.Add(new global::Agent.ProjectNewProject { Key = key, Name = Clean(g.Name) });
        }
        foreach (var g in included)
        {
            string projectRef = "";
            if (g.Kind == OrganizerGroupKind.Existing && !b.ProjectRefs.TryGetValue(g.ProjectId ?? "", out projectRef!)) return null;
            foreach (var chat in g.Members)
            {
                if (!b.ChatRefs.TryGetValue(chat, out var chatRef)) return null;
                request.Assignments.Add(new global::Agent.OrganizerAssignment
                {
                    ChatRef = chatRef, ProjectRef = projectRef,
                    NewProjectKey = g.Kind == OrganizerGroupKind.New ? keys[g.Key] : "",
                });
            }
        }
        return request;
    }

    /// <summary>
    /// Re-checks the edited review against a newer snapshot, keeping the user's edits: chats filed
    /// elsewhere or gone are dropped, groups whose project was deleted go to Needs review, and existing
    /// project names are refreshed. The review then targets the new revision.
    /// </summary>
    public void Rebase(ProjectState state, IReadOnlyList<ChatSummary> history)
    {
        // Chats known only from the agent's review stay known; membership still decides eligibility,
        // and the agent re-checks every chat at Apply.
        var known = new Dictionary<string, ChatSummary>(StringComparer.Ordinal);
        foreach (var c in history) known.TryAdd(c.Id, c);
        if (Binding != null)
            foreach (var id in AllChats)
                if (!known.ContainsKey(id) && chats.TryGetValue(id, out var c)) known[id] = c;
        var dropped = 0;
        bool Keep(string id)
        {
            var ok = known.ContainsKey(id) && state.ProjectOf(id) == null && (Scope.IncludeArchived || !known[id].Archived);
            if (!ok) dropped++;
            return ok;
        }
        foreach (var g in groups.ToArray())
        {
            g.Members.RemoveAll(id => !Keep(id));
            if (g.Kind == OrganizerGroupKind.Existing)
            {
                if (state.Projects.FirstOrDefault(p => p.Id == g.ProjectId) is { } p) g.Name = p.Name;
                else
                {
                    review.AddRange(g.Members);
                    groups.Remove(g);
                    continue;
                }
            }
            if (g.Members.Count == 0) groups.Remove(g);
        }
        review.RemoveAll(id => !Keep(id));
        unfiled.RemoveAll(id => !Keep(id));
        foreach (var c in known.Values) chats[c.Id] = c;
        projects = state.Projects;
        DroppedByRefresh = dropped;
        Revision = state.Revision;
    }

}
