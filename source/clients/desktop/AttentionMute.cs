namespace Cercano.Desktop;

// Hides one waiting chat's notifications until that chat runs again. The request itself is untouched:
// it stays in the transcript and can still be answered. Mutes last as long as this window's view model.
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

    /// <summary>Mutes a chat that needs input. Never selects, answers or stops it.</summary>
    public void MuteAttention(object? chatId)
    {
        if (chatId is not string chat || !NeedsInput(chat)) return;
        muted[chat] = new()
        {
            Listed = listedPauses.Contains(chat),
            Turn = executions.LastOrDefault(e => e.Child == chat)?.Turn
        };
        RefreshInputAttention();
        Changed(nameof(HasHiddenApproval));
    }

    // Callers refresh attention once the event that ended the mute has been applied.
    private bool EndMute(string chat)
    {
        if (!muted.Remove(chat)) return false;
        Changed(nameof(HasHiddenApproval));
        return true;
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
        mute.Turn ??= turn;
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
    }
}
