namespace Cercano.Desktop;

// Hides one waiting chat's notifications until that chat runs again. The request itself is untouched:
// it stays in the transcript and can still be answered. Mutes are saved per agent beside the navigation
// preferences (AttentionMuteStore), so they outlast a restart; models without a store keep them in memory.
public sealed partial class WorkspaceViewModel
{
    private sealed class Mute
    {
        /// Requests known to be open, by source. One that closes was answered, so the chat continued.
        public HashSet<string> Requests { get; } = new(StringComparer.Ordinal);
        /// The agent's chat list reported the pause, so the list can also report its end.
        public bool Listed { get; set; }
        /// The watched run's turn that is waiting. Attaching replays it, which is not a new start.
        public (string Epoch, ulong Generation)? Turn { get; set; }
    }

    private readonly Dictionary<string, Mute> muted = new(StringComparer.Ordinal);
    private AttentionMuteStore? muteStore;
    private ChatNavigation? muteStoreFor;

    public bool IsMuted(string chatId) => muted.ContainsKey(chatId);

    /// <summary>Mutes a chat that needs input. Never selects, answers or stops it.</summary>
    public void MuteAttention(object? chatId)
    {
        if (chatId is not string chat || !NeedsInput(chat)) return;
        muted[chat] = new()
        {
            Listed = listedPauses.Contains(chat),
            Turn = executions.LastOrDefault(e => e.Child == chat)?.Turn
        };
        RefreshInputAttention(); // records the open requests, then saves
        SaveMutes();
        Changed(nameof(HasHiddenApproval));
        Changed(nameof(Sidebar));
    }

    /// <summary>Shows a muted chat's pending requests again at once. Never selects, answers or stops it.</summary>
    public void UnmuteAttention(object? chatId)
    {
        if (chatId is not string chat || !EndMute(chat)) return;
        RefreshInputAttention();
    }

    // Callers refresh attention once the event that ended the mute has been applied.
    private bool EndMute(string chat)
    {
        if (!muted.Remove(chat)) return false;
        SaveMutes();
        Changed(nameof(HasHiddenApproval));
        Changed(nameof(Sidebar)); // the row's Unmute goes
        return true;
    }

    // Called with the navigation scope, before the agent's first list, so a restored mute never alerts.
    // Another agent's mutes never carry over: chat IDs are only meaningful to the agent that made them.
    private void RestoreMutes(string previousScope)
    {
        if (previousScope.Length != 0 && previousScope != scope) muted.Clear();
        if (navigation == null) return;
        if (!ReferenceEquals(muteStoreFor, navigation))
        {
            muteStoreFor = navigation;
            muteStore = new AttentionMuteStore(Path.Combine(Path.GetDirectoryName(navigation.FilePath)!, AttentionMuteStore.FileName));
        }
        if (scope.Length == 0) return;
        foreach (var saved in muteStore!.Get(scope))
        {
            if (muted.ContainsKey(saved.Id)) continue; // this window's record is newer
            var mute = new Mute
            {
                Listed = saved.Listed,
                Turn = saved.Generation is { } generation ? (saved.Epoch ?? "", generation) : null
            };
            mute.Requests.UnionWith(saved.Requests ?? []);
            muted[saved.Id] = mute;
        }
        SaveMutes(); // mutes made before the store was known
        if (agent != null) RefreshInputAttention();
        Changed(nameof(HasHiddenApproval));
    }

    // Only what identifies the chat's end of waiting. A prompt this window showed has no identity that
    // survives a restart, so it is not saved; a recorded or listed pause is, because the list reports it.
    private void SaveMutes()
    {
        if (muteStore == null || scope.Length == 0) return;
        try
        {
            // A mute with nothing that can later show the chat ran again would silence its next request
            // after a restart, so it lasts only for this window.
            muteStore.Set(scope, muted.Select(m => new SavedMute(m.Key,
                m.Value.Listed || listedPauses.Contains(m.Key) || pauses.ContainsKey(m.Key),
                m.Value.Turn?.Epoch, m.Value.Turn?.Generation,
                [.. m.Value.Requests.Where(r => !r.StartsWith("prompt:", StringComparison.Ordinal))]))
                .Where(m => m.Listed || m.Generation != null || m.Requests!.Length != 0));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = "Could not save muted chats."; // the mute still holds for this window
        }
    }

    // Only a complete inventory; chats kept locally (muted ones included) are in it.
    private void PruneMutes(IReadOnlySet<string> existing)
    {
        foreach (var chat in muted.Keys.Where(c => !existing.Contains(c)).ToArray()) muted.Remove(chat);
        SaveMutes();
    }

    private void AlertFor(string chat)
    {
        if (!muted.ContainsKey(chat)) Alerts?.Pending();
    }

    // True when this event belongs to a later turn than the one that was muted.
    private bool EndMuteOnNewTurn(ExecutionChat run, string chat, Agent.StreamProcessResponse update)
    {
        if (update.EventSequence == 0) return false;
        var turn = (update.TurnEpoch, update.TurnGeneration);
        run.Turn = turn;
        if (!muted.TryGetValue(chat, out var mute)) return false;
        if (mute.Turn == null)
        {
            mute.Turn = turn;
            SaveMutes();
        }
        return mute.Turn != turn && EndMute(chat);
    }

    private void EndMutesOfListedResumes(IEnumerable<ChatSummary> listed)
    {
        foreach (var chat in listed)
        {
            if (!muted.TryGetValue(chat.Id, out var mute)) continue;
            if (chat.Paused) mute.Listed = true;
            else if (mute.Listed && !pauses.ContainsKey(chat.Id)) EndMute(chat.Id);
        }
        SaveMutes();
    }

    // A source that is disconnected knows nothing about its requests, so it cannot end a mute.
    private void EndMutesOfAnsweredRequests()
    {
        if (muted.Count == 0 || lifetime.IsCancellationRequested) return;
        foreach (var (chat, mute) in muted.ToArray())
        {
            var answered = false;
            void Compare(string source, IEnumerable<string> ids)
            {
                var open = ids.Select(id => source + id).ToHashSet(StringComparer.Ordinal);
                answered |= mute.Requests.Any(r => r.StartsWith(source, StringComparison.Ordinal) && !open.Contains(r));
                mute.Requests.UnionWith(open);
            }
            foreach (var session in retained.Values.Append(agent).OfType<AgentSession>())
                if (session.PinnedConversation == chat && OwnsTurn(chat, session) &&
                    session.InputQuestions() is { HasSnapshot: true } state) Compare("session:", state.RequestIds);
            if (executions.LastOrDefault(e => e.Child == chat)?.OpenRequests is { } requests) Compare("run:", requests);
            // One slot per chat: a parallel request replaces the shown one without the chat continuing.
            if (!prompts.TryGetValue(chat, out var prompt)) Compare("prompt:", []);
            else if (prompt.Sender is not AgentSession { PinnedConversation: not null }) Compare("prompt:", [""]);
            if (answered) EndMute(chat);
        }
        SaveMutes();
    }
}
