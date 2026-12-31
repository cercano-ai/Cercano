namespace Cercano.Desktop;

/// <summary>One destination in a chat's Move to project menu. A null <see cref="ProjectId"/> is Unfiled.</summary>
public sealed record ProjectTarget(string? ProjectId, string Name, bool Current);

// Phase 3 item 2: the organizer commands the sidebar controls call. Every change goes through
// the Phase 2 adapter (ChangeProjectsAsync), so each is one shared Undo step. Filing is
// metadata only: no chat is deleted, opened, re-pathed or reselected here.
public sealed partial class WorkspaceViewModel
{
    internal const string UnfiledName = "Unfiled";

    /// <summary>True when this agent stores named projects and this client may change them.</summary>
    public bool CanOrganizeProjects => NamedProjects && !Viewing;

    public ProjectInfo? FindProject(string? projectId) =>
        projectId == null ? null : projectState.Projects.FirstOrDefault(p => p.Id == projectId);

    /// <summary>Every project in sidebar order, then Unfiled. The chat's current place is marked.</summary>
    public IReadOnlyList<ProjectTarget> ProjectTargets(ChatSummary chat)
    {
        var current = projectState.ProjectOf(chat.Id);
        return
        [
            .. projectState.Projects
                .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Id, StringComparer.Ordinal)
                .Select(p => new ProjectTarget(p.Id, p.Name, p.Id == current)),
            new ProjectTarget(null, UnfiledName, current == null),
        ];
    }

    /// <summary>The confirmation text for deleting a project: its chats become Unfiled and are kept.</summary>
    public static string DeleteProjectExplanation(ProjectInfo project) =>
        $"Delete project “{project.Name}”? " + project.MemberCount switch
        {
            0 => "It has no chats.",
            1 => "Its 1 chat moves to Unfiled.",
            var n => $"Its {n} chats move to Unfiled.",
        } + " No chats are deleted, and no chat's folder changes.";

    public Task<ProjectOutcome> CreateProjectAsync(string name, string? defaultDir) =>
        ChangeProjectsAsync(ProjectChange.Create(name.Trim(), Blank(defaultDir)));

    public Task<ProjectOutcome> RenameProjectAsync(string projectId, string name) =>
        ChangeProjectsAsync(ProjectChange.Rename(projectId, name.Trim()));

    /// <summary>Blank clears the default directory. Existing chats keep their folders.</summary>
    public Task<ProjectOutcome> SetProjectDirectoryAsync(string projectId, string? defaultDir) =>
        ChangeProjectsAsync(ProjectChange.SetDefaultDir(projectId, Blank(defaultDir)));

    public async Task<ProjectOutcome> DeleteProjectAsync(string projectId)
    {
        var name = FindProject(projectId)?.Name;
        var outcome = await ChangeProjectsAsync(ProjectChange.Delete(projectId));
        if (outcome == ProjectOutcome.Applied && name != null) Status = $"Deleted project “{name}”. Its chats are now Unfiled.";
        return outcome;
    }

    /// <summary>Files a chat in a project, or Unfiled when <paramref name="projectId"/> is null. Its directory never changes.</summary>
    public Task<ProjectOutcome> MoveChatToProjectAsync(ChatSummary chat, string? projectId)
    {
        // Dropping a chat on its own group is not an action and must not add an Undo step.
        if (NamedProjects && projectState.ProjectOf(chat.Id) == projectId) return Task.FromResult(ProjectOutcome.NoOp);
        return ChangeProjectsAsync(ProjectChange.Move(chat.Id, projectId));
    }

    internal static bool ValidProjectDirectory(string? dir) => ProjectChange.DirOk(Blank(dir) ?? "");

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
