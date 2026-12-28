namespace Cercano.Desktop;

// Per-chat prompt queue with terminal parity (cli/internal/ui/model.go): a prompt
// submitted while the chat's reply streams is staged FIFO and sent when the reply
// completes; Stop cancels the current reply and starts the next staged prompt;
// submitting an empty editor while staged prompts exist steers silently (cancel and
// send the next now); a turn blocked only on task_wait is steered on first submit.
public sealed partial class WorkspaceViewModel
{
    private sealed record QueuedPrompt(string Text, IReadOnlyDictionary<int, DraftImage> Images, InteractionScope Scope,
        bool HeldForSubmit = false);
    private readonly Dictionary<string, List<QueuedPrompt>> queues = new();

    public bool HasQueuedPrompts => QueuedPrompts.Count != 0;

    /// The selected chat's staged prompts, oldest first.
    public IReadOnlyList<string> QueuedPrompts => selected != null && queues.TryGetValue(selected.Id, out var queue)
        ? queue.Select(p => p.Text).ToArray() : [];

    public bool CanSubmit => CanSend || CanQueue || CanSteer || CanResumeQueue;

    // Restored prompts require explicit submission; a later turn must not drain them.
    private bool HasDrainableQueue(string id) => queues.TryGetValue(id, out var queue) &&
        queue.Count != 0 && !queue[0].HeldForSubmit;

    // The selected chat is ours and its reply is streaming.
    private Reply? BusyReply => MainVisible && !Viewing && !ChangingChat && !DraftHandoffPending && !lifetime.IsCancellationRequested &&
        selected != null && Owns(selected.Id) && active.TryGetValue(selected.Id, out var reply) ? reply : null;

    // Slash commands are never staged: local ones run now (CanSend), the rest are refused by Send.
    public bool CanQueue => BusyReply != null && agent is ITurnSession service &&
        !string.IsNullOrWhiteSpace(Draft) && !Draft.TrimStart().StartsWith('/') &&
        (!HasThumbnails || service is IImageTurnSession && !imagesTooLarge);

    private bool CanSteer => BusyReply != null && string.IsNullOrWhiteSpace(Draft) && HasDrainableQueue(selected!.Id);

    // After history recovery the chat is idle with prompts still staged: an empty submit resumes them.
    private bool CanResumeQueue => MainVisible && !Viewing && !ChangingChat && !DraftHandoffPending && !resolvingRepo && reading == null &&
        sessionModelPicker == null && !lifetime.IsCancellationRequested && string.IsNullOrWhiteSpace(Draft) &&
        selected is { } chat && !active.ContainsKey(chat.Id) && Owns(chat.Id) && !interrupted.Contains(chat.Id) &&
        queues.TryGetValue(chat.Id, out var queue) && queue.Count != 0 && agent is ITurnSession service &&
        (queue[0].Images.Count == 0 || service is IImageTurnSession);

    /// Idle: the normal Send. Busy: stage the draft, or steer when the editor is empty.
    public Task Submit() => SubmitCore(BeginInteraction());
    internal Task SubmitFromShortcut(InteractionScope scope) => SubmitCore(scope);

    private async Task SubmitCore(InteractionScope scope)
    {
        void Submitted(InteractionOutcome outcome) => RecordInteraction(InteractionEvent.Submit, scope, outcome, snapshot: true);
        if (CanSend) { await Send(scope); return; }
        if (CanQueue)
        {
            var reply = BusyReply!;
            var images = ReferencedImages();
            draftImages.Remove(selected!.Id);
            if (!queues.TryGetValue(selected.Id, out var queue)) queues[selected.Id] = queue = [];
            queue.Add(new(Draft, images, scope));
            Submitted(InteractionOutcome.Queued);
            Draft = "";
            QueueChanged();
            if (reply.Output.WaitBlockedOnly && HasDrainableQueue(selected.Id)) Steer(reply);
            return;
        }
        if (CanSteer) { Submitted(InteractionOutcome.Steered); Steer(BusyReply!); return; }
        if (CanResumeQueue && agent is ITurnSession service && selected is { } chat)
        {
            Submitted(InteractionOutcome.ResumedQueue);
            var next = Dequeue(chat.Id)!;
            await RunTurns(service, chat, Transcript, next.Text, next.HeldForSubmit ? scope : next.Scope, () => ProjectImages(next.Text, next.Images));
            return;
        }
        Submitted(InteractionOutcome.Blocked);
    }

    /// Restores the newest staged prompt (with its images) into an empty editor.
    public bool TryUnstageLast()
    {
        if (!MainVisible || Viewing || DraftHandoffPending || selected == null || Draft.Length != 0 ||
            !queues.TryGetValue(selected.Id, out var queue) || queue.Count == 0) return false;
        var last = queue[^1];
        queue.RemoveAt(queue.Count - 1);
        if (queue.Count == 0) queues.Remove(selected.Id);
        RestoreImages(last.Images);
        Draft = last.Text;
        QueueChanged();
        return true;
    }

    private QueuedPrompt? Dequeue(string id)
    {
        if (!queues.TryGetValue(id, out var queue) || queue.Count == 0) return null;
        var next = queue[0];
        queue.RemoveAt(0);
        if (queue.Count == 0) queues.Remove(id);
        QueueChanged();
        return next;
    }

    // Cancel only the foreground reply; the turn loop then sends the next staged prompt.
    private static void Steer(Reply reply)
    {
        reply.Advance = true;
        reply.Silent = true;
        reply.Stop.Cancel();
    }

    private bool CanDrain(string id, ITurnSession service) => HasDrainableQueue(id) && ReferenceEquals(agent, service) &&
        !lifetime.IsCancellationRequested && Owns(id) && !interrupted.Contains(id);

    private void QueueChanged()
    {
        Changed(nameof(QueuedPrompts));
        Changed(nameof(HasQueuedPrompts));
        Changed(nameof(CanSubmit));
        Changed(nameof(CanQueue));
    }
}
