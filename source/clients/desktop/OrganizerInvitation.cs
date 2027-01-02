using System.Text.Json;
using Grpc.Core;

namespace Cercano.Desktop;

/// <summary>Unfiled conversations eligible for the organizer: active ones, and archived ones (excluded by default).</summary>
/// <remarks>Truncated: the agent has more eligible chats than one organizer run covers.</remarks>
public sealed record OrganizerCounts(int Unfiled, int ArchivedUnfiled, bool Truncated = false);

/// <summary>
/// Optional agent-side counts (Phase 5 count contract). Sessions that implement it answer for the
/// whole history; others, or a failed/unimplemented read, are counted from the discovered list.
/// </summary>
public interface IOrganizerCountSession
{
    Task<OrganizerCounts> GetOrganizerCountsAsync(CancellationToken token);
}

// Phase 5 item 1: after a successful history discovery on an agent that stores projects, offer
// Organize projects once for pre-existing unfiled chats. The window opens the organizer's scope
// step for it (MainWindowOrganizerInvitation.cs), or shows the sidebar banner while something else
// is in the way. Neither starts analysis. Opening the organizer, "Not now", or a first discovery
// with nothing unfiled answers it for this agent, persisted locally. The entry points stay available.
public sealed partial class WorkspaceViewModel
{
    private bool organizerDiscovered;
    private long organizerDiscovery;
    private HashSet<string> organizerDiscoveredIds = new(StringComparer.Ordinal);
    private OrganizerCounts? agentOrganizerCounts;
    private long agentCountsRevision = -1;
    private bool agentCountsFailed;
    private bool readingAgentCounts;
    private bool organizerInvitationShown;
    private readonly HashSet<string> organizerAnsweredThisSession = new(StringComparer.Ordinal);
    private OrganizerInvitationStore? invitationStore;
    private ChatNavigation? invitationStoreFor;
    private bool invitationStoreSet;

    /// <summary>Local answered-invitation store; defaults to a file beside the navigation preferences.</summary>
    internal OrganizerInvitationStore? OrganizerInvitations
    {
        get
        {
            if (invitationStoreSet) return invitationStore;
            if (navigation == null) return null;
            if (!ReferenceEquals(invitationStoreFor, navigation))
            {
                invitationStoreFor = navigation;
                invitationStore = new OrganizerInvitationStore(Path.Combine(
                    Path.GetDirectoryName(navigation.FilePath)!, OrganizerInvitationStore.FileName));
            }
            return invitationStore;
        }
        set
        {
            invitationStoreSet = true;
            invitationStore = value;
            RefreshOrganizerInvitation();
        }
    }

    /// <summary>The organizer may be opened from Projects, Unfiled or the invitation.</summary>
    public bool CanOpenProjectOrganizer => CanOrganizeProjects;

    public OrganizerCounts OrganizerCounts => agentOrganizerCounts ?? LocalOrganizerCounts();

    public bool ShowOrganizerInvitation => organizerInvitationShown;

    public string OrganizerInvitationText
    {
        get
        {
            var counts = OrganizerCounts;
            var text = counts.Unfiled == 1
                ? "1 earlier chat is not in a project."
                : $"{counts.Unfiled} earlier chats are not in a project.";
            text += " Organize projects can suggest where they belong. Nothing is analyzed until you start.";
            if (counts.ArchivedUnfiled > 0)
                text += counts.ArchivedUnfiled == 1
                    ? " 1 archived chat is left out unless you include it."
                    : $" {counts.ArchivedUnfiled} archived chats are left out unless you include them.";
            if (counts.Truncated)
                text += " One run covers only part of them; run Organize projects again for the rest.";
            return text;
        }
    }

    /// <summary>Not now, or accepting: the invitation is not shown again for this agent.</summary>
    public void AnswerOrganizerInvitation()
    {
        MarkOrganizerAnswered();
        RefreshOrganizerInvitation();
    }

    // Called from LoadAsync once the agent's list succeeded: these are the pre-existing chats.
    private void OrganizerHistoryDiscovered(IEnumerable<ChatSummary> chats)
    {
        organizerDiscovered = true;
        organizerDiscovery++;
        organizerDiscoveredIds = new(chats.Select(c => c.Id), StringComparer.Ordinal);
        ResetOrganizerCounts();
    }

    private void ResetOrganizerCounts()
    {
        agentOrganizerCounts = null;
        agentCountsRevision = -1;
        agentCountsFailed = false;
        readingAgentCounts = false;
    }

    private OrganizerCounts LocalOrganizerCounts()
    {
        if (!NamedProjects) return new(0, 0);
        int unfiled = 0, archived = 0;
        foreach (var chat in history)
        {
            if (!organizerDiscoveredIds.Contains(chat.Id) || projectState.ProjectOf(chat.Id) != null) continue;
            if (chat.Archived) archived++;
            else unfiled++;
        }
        return new(unfiled, archived);
    }

    private bool OrganizerAnswered() =>
        organizerAnsweredThisSession.Contains(scope) || (scope.Length != 0 && OrganizerInvitations?.Answered(scope) == true);

    private void MarkOrganizerAnswered()
    {
        organizerAnsweredThisSession.Add(scope);
        if (scope.Length == 0) return;
        try { OrganizerInvitations?.MarkAnswered(scope); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Session-only: the choice still holds for this window.
        }
    }

    // Republished with the sidebar (history, membership, scope and support all change it).
    private void RefreshOrganizerInvitation()
    {
        var show = false;
        // The scope step uses these counts too, so keep them current after the invitation is answered.
        if (organizerDiscovered && CanOrganizeProjects) ReadAgentOrganizerCounts();
        if (organizerDiscovered && CanOrganizeProjects && !OrganizerAnswered())
        {
            var ready = ProjectConnection is not IOrganizerCountSession || agentOrganizerCounts != null || agentCountsFailed;
            if (ready)
            {
                if (OrganizerCounts.Unfiled > 0) show = true;
                // Nothing unfiled in a non-empty first discovery (or everything filed while
                // offered): there is nothing to invite for, and later chats use the entry points.
                // A zero counted from the discovered list after the agent's count failed may cover
                // only part of the history, so it hides the invitation for this window only.
                else if (organizerDiscoveredIds.Count != 0 || organizerInvitationShown)
                {
                    if (ProjectConnection is null or IOrganizerCountSession && agentOrganizerCounts == null) organizerAnsweredThisSession.Add(scope);
                    else MarkOrganizerAnswered();
                }
            }
        }
        var changed = show != organizerInvitationShown;
        organizerInvitationShown = show;
        if (changed) Changed(nameof(ShowOrganizerInvitation));
        Changed(nameof(OrganizerInvitationText));
        Changed(nameof(OrganizerCounts));
        Changed(nameof(CanOpenProjectOrganizer));
    }

    private void ReadAgentOrganizerCounts()
    {
        var connection = ProjectConnection;
        if (connection is not IOrganizerCountSession session || readingAgentCounts || agentCountsFailed ||
            agentCountsRevision == projectState.Revision) return;
        readingAgentCounts = true;
        var discovery = organizerDiscovery;
        var token = lifetime;
        var revision = projectState.Revision;
        _ = Read();

        async Task Read()
        {
            OrganizerCounts? counts = null;
            var failed = false;
            try { counts = await session.GetOrganizerCountsAsync(token); }
            catch (Exception error) when (error is RpcException or OperationCanceledException or IOException or InvalidOperationException)
            {
                failed = true; // older agent or transport loss: count the discovered list instead
            }
            if (discovery != organizerDiscovery || token != lifetime) return;
            readingAgentCounts = false;
            if (!ProjectAttached(connection))
            {
                RefreshOrganizerInvitation(); // that connection is gone: ask the one serving projects now
                return;
            }
            agentCountsFailed = failed;
            if (counts != null) (agentOrganizerCounts, agentCountsRevision) = (counts, revision);
            RefreshOrganizerInvitation();
            if (counts != null && organizerStep == OrganizerStep.Scope) Changed(nameof(OrganizerCandidateCount));
        }
    }
}

/// <summary>
/// Device-local record of agents whose organizer invitation was answered. Stores only the
/// hashed navigation scope; a sibling of chat-navigation.json, so that file's format is unchanged.
/// </summary>
internal sealed class OrganizerInvitationStore
{
    internal const string FileName = "organizer-invitation.json";
    private readonly object gate = new();
    private readonly string path;
    private HashSet<string> answered;

    internal OrganizerInvitationStore(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Use an absolute path.", nameof(path));
        this.path = Path.GetFullPath(path);
        answered = Load(this.path);
    }

    internal bool Answered(string scope)
    {
        lock (gate) return answered.Contains(scope);
    }

    internal void MarkAnswered(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        lock (gate)
        {
            if (answered.Contains(scope)) return;
            var next = new HashSet<string>(answered, StringComparer.Ordinal) { scope };
            Save(next);
            answered = next;
        }
    }

    private sealed record Saved(string[]? Answered);

    private static HashSet<string> Load(string path)
    {
        try
        {
            using var input = File.OpenRead(path);
            var saved = JsonSerializer.Deserialize<Saved>(input);
            return new((saved?.Answered ?? []).Where(s => !string.IsNullOrWhiteSpace(s)), StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException or UnauthorizedAccessException or IOException)
        {
            return new(StringComparer.Ordinal); // unreadable optional state: offer again rather than fail
        }
    }

    private void Save(HashSet<string> next)
    {
        var directory = Path.GetDirectoryName(path)!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var temporary = Path.Combine(directory, $".organizer-invitation-{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var output = new FileStream(temporary, options))
            {
                JsonSerializer.Serialize(output, new Saved([.. next.Order(StringComparer.Ordinal)]));
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
