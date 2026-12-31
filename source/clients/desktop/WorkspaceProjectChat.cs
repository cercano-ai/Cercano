namespace Cercano.Desktop;

// Phase 3 item 3: "New chat in project". The agent creates one ordinary chat row inside the
// project in an explicitly chosen folder (CreateProjectChatAsync); the client then opens that
// exact row through normal selection, so the first Send resumes it like any saved chat. Nothing
// here starts a second chat, moves or re-paths an existing chat, or substitutes another folder.
public sealed partial class WorkspaceViewModel
{
    internal const string ProjectChatFolderRequired = "Choose a full folder path for the new chat. Nothing was created.";
    internal const string ProjectChatNotOpened = "The chat was created in the project, but it could not be opened. Select it in the sidebar.";

    /// <summary>
    /// The folder of an unconfirmed "New chat in project" request for <paramref name="projectId"/>, or null.
    /// A retry must resend exactly this folder so the agent replays it instead of creating another chat.
    /// </summary>
    internal string? PendingProjectChatFolder(string projectId) =>
        pendingProjectChat is { } pending && pending.ProjectId == projectId && pending.WorkDir.Length != 0 ? pending.WorkDir : null;

    /// <summary>
    /// The folder an ordinary new chat starts in (the same <see cref="AgentSession.ResolveFolder"/> source the
    /// first Send of a plain New chat uses), offered only to prefill a project without a default directory.
    /// Empty when viewing or when that folder is not a safe, existing, fully qualified non-root directory, so
    /// the user is asked to type one instead of being handed a questionable path.
    /// </summary>
    internal string OrdinaryNewChatFolder =>
        Viewing ? "" : SafeNewChatFolder(AgentSession.ResolveFolder("").Folder);

    internal static string SafeNewChatFolder(string? candidate)
    {
        var dir = Blank(candidate);
        if (dir == null || dir.Contains('\0') || !Path.IsPathFullyQualified(dir)) return "";
        if (Path.GetPathRoot(dir) is { } root && Path.TrimEndingDirectorySeparator(root) == Path.TrimEndingDirectorySeparator(dir)) return "";
        return Directory.Exists(dir) ? dir : "";
    }

    /// <summary>
    /// Creates a chat in <paramref name="projectId"/> starting in <paramref name="folder"/> (required, fully
    /// qualified) and opens it. Blank folders are refused rather than defaulted, and the agent must confirm
    /// that exact folder. A created chat that cannot be selected stays Applied (it exists and must not be
    /// created again) with a status saying how to open it.
    /// </summary>
    public async Task<ProjectChatResult> NewChatInProjectAsync(string projectId, string? folder)
    {
        var dir = Blank(folder);
        if (dir == null || !Path.IsPathFullyQualified(dir))
        {
            Status = ProjectChatFolderRequired;
            return new(ProjectOutcome.Unavailable);
        }
        // An unconfirmed request for this project may only be resent unchanged.
        if (PendingProjectChatFolder(projectId) is { } pending && pending != dir)
        {
            Status = ProjectsUnconfirmed;
            return new(ProjectOutcome.Unconfirmed);
        }
        var made = await CreateProjectChatAsync(projectId, dir);
        if (made is not { Outcome: ProjectOutcome.Applied, ConversationId: { } id }) return made;
        if (!OpenCreatedProjectChat(id)) Status = ProjectChatNotOpened;
        return made;
    }

    // Normal activation of the returned row: never AcquireChat/StartChat, which would make another chat.
    private bool OpenCreatedProjectChat(string id)
    {
        if (Viewing || ChangingChat || lifetime.IsCancellationRequested) return false;
        if (history.FirstOrDefault(c => c.Id == id) is not { } chat) return false;
        Query = "";
        Selected = chat;
        return Selected?.Id == id;
    }
}
