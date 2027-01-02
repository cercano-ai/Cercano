using Grpc.Core;

namespace Cercano.Desktop;

public sealed partial class WorkspaceViewModel
{
    private sealed record Reply(TranscriptRows Rows, CancellationTokenSource Stop, TurnOutput Output)
    {
        public bool Advance { get; set; } // a deliberate Stop/steer: continue with the queue
        public bool Silent { get; set; }  // steering adds no stop notice
    }
    private readonly Dictionary<string, Reply> active = new();
    private readonly HashSet<string> startedHere = new();
    private readonly HashSet<string> interrupted = new();
    // Wall clock for the turn spinners; tests substitute a manual clock.
    internal Func<DateTimeOffset>? TurnClock { get; set; }
    internal event Action<string>? WorkingChatChanged;
    // Sidebar activity only: a main turn, a live sub-agent of the followed parent, or a
    // verified running sub-agent of a background parent. Send/Stop guards keep reading
    // `active` directly.
    internal bool IsChatWorking(string id) => active.ContainsKey(id) || ExecutionWorking(id) || subagentWorkingParent == id ||
        backgroundActivity.GetValueOrDefault(id) is { Running.Count: > 0 };

    private void RemoveActiveReply(string id, Reply reply)
    {
        active.Remove(id);
        drivenHere.Add(id);
        reply.Stop.Dispose();
        WorkingChatChanged?.Invoke(id);
        UpdateActions();
    }
    public bool CanStop => MainVisible && selected != null && active.ContainsKey(selected.Id);
    public string WorkingFolder
    {
        get
        {
            if (Viewing || agent is not IWorkspaceTurnSession) return "";
            var (folder, debug) = AgentSession.ResolveFolder(Transcript.DevWorkDir);
            return (debug ? "DEV · " : "Folder · ") + folder;
        }
    }
    private bool resolvingRepo;
    public bool CanSend => SendBlock == SendDisabled.None;

    // One source of truth for the Send guard and its safe diagnostic reason.
    private SendDisabled SendBlock
    {
        get
        {
            if (ChangingChat || DraftHandoffPending) return SendDisabled.ChangingChat;
            if (resolvingRepo) return SendDisabled.ResolvingRepository;
            if (!MainVisible) return SendDisabled.ComposerHidden;
            if (ContextCommand)
            {
                if (Viewing) return SendDisabled.Viewing;
                if (openingContext || CanStop) return SendDisabled.ContextBusy;
                if (lifetime.IsCancellationRequested) return SendDisabled.SessionEnded;
                return PickProjectContext == null ? SendDisabled.ContextUnavailable : SendDisabled.None;
            }
            if (LocalCommand)
            {
                if (Viewing) return SendDisabled.Viewing;
                return lifetime.IsCancellationRequested ? SendDisabled.SessionEnded : SendDisabled.None;
            }
            if (agent is not ITurnSession service) return SendDisabled.NoTurnSession;
            if (lifetime.IsCancellationRequested) return SendDisabled.SessionEnded;
            if (CanStop) return SendDisabled.TurnActive;
            if (SavingSessionModel(selected?.Id)) return SendDisabled.SavingModel;
            if (reading != null) return SendDisabled.HistoryLoading;
            if (selected == null ? service.PinnedConversation != null : !Owns(selected.Id))
                return LostControl && selected?.Id == OwnerId ? SendDisabled.OwnershipLost : SendDisabled.NoOwnership;
            if (selected != null && interrupted.Contains(selected.Id)) return SendDisabled.HistoryNeedsCheck;
            if (ViewOnlyRun(selected?.Id)) return SendDisabled.NoOwnership;
            if (HasThumbnails)
            {
                if (service is not IImageTurnSession) return SendDisabled.UnsupportedAttachments;
                if (imagesTooLarge) return SendDisabled.AttachmentsTooLarge;
            }
            return string.IsNullOrWhiteSpace(Draft) ? SendDisabled.EmptyDraft : SendDisabled.None;
        }
    }

    public bool CanCheckHistory => MainVisible && selected != null && interrupted.Contains(selected.Id) &&
        !CanStop && reading == null && agent != null && !lifetime.IsCancellationRequested;

    public async Task CheckHistory()
    {
        if (!CanCheckHistory || selected == null || agent == null) return;
        var id = selected.Id;
        var fresh = new TranscriptRows
        {
            ScrollBookmark = Transcript.ScrollBookmark,
            ExpandedToolGroups = new(Transcript.ExpandedToolGroups, StringComparer.Ordinal)
        };
        HistoryLoaded = ReadAsync(agent, id, fresh, stage: true);
        UpdateActions();
        await HistoryLoaded;
    }

    private void UpdateActions()
    {
        Changed(nameof(ChangingChat));
        Changed(nameof(CanEditSelectedDraft));
        Changed(nameof(ShowRestartWithUpdate));
        Changed(nameof(CanRestartWithUpdate));
        Changed(nameof(CanResumeChat));
        UpdateSidebarNewChat();
        Changed(nameof(WorkingFolder));
        Changed(nameof(ProfileLabel));
        Changed(nameof(HasProfile));
        Changed(nameof(CurrentPrompt));
        Changed(nameof(CurrentAuth));
        Changed(nameof(CurrentRollover));
        Changed(nameof(HasHiddenApproval));
        Changed(nameof(CanCheckHistory));
        Changed(nameof(CanStop));
        Changed(nameof(CanSend));
        Changed(nameof(QueuedPrompts));
        Changed(nameof(HasQueuedPrompts));
        Changed(nameof(CanSubmit));
        Changed(nameof(CanQueue));
    }

    public void Stop()
    {
        if (!CanStop || selected == null || !active.TryGetValue(selected.Id, out var reply)) return;
        reply.Advance = HasDrainableQueue(selected.Id);
        reply.Stop.Cancel();
        RefreshInputAttention();
    }

    public Task Send() => Send(BeginInteraction());

    private async Task Send(InteractionScope scope, Action? restoreUnanswered = null)
    {
        void Submitted(InteractionOutcome outcome) => RecordInteraction(InteractionEvent.Submit, scope, outcome, snapshot: true);
        if (!CanSend) { Submitted(InteractionOutcome.Blocked); return; }
        if (LocalCommand) { Submitted(InteractionOutcome.Local); await RunLocalCommand(); return; }
        if (Draft.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() == "/c")
        {
            if (!HasThumbnails && OpenContextSettings != null && Draft.Trim() == "/c")
            {
                Draft = "";
                Submitted(InteractionOutcome.Local);
                OpenContextSettings();
            }
            else { Submitted(InteractionOutcome.Rejected); Status = "Use /c without arguments to open Context settings."; }
            return;
        }
        if (string.Equals(Draft.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(), "/setup", StringComparison.OrdinalIgnoreCase))
        {
            if (!HasThumbnails && OpenSetup != null && Draft.Trim().Equals("/setup", StringComparison.OrdinalIgnoreCase))
            {
                Draft = "";
                Submitted(InteractionOutcome.Local);
                OpenSetup();
            }
            else { Submitted(InteractionOutcome.Rejected); Status = "Use /setup without arguments to review processing settings."; }
            return;
        }
        if (ContextCommand) { Submitted(InteractionOutcome.Local); await OpenProjectContext(); return; }
        if (agent is not ITurnSession service) { Submitted(InteractionOutcome.Blocked); return; }
        // These terminal commands can carry credentials. Never put their arguments
        // in the transcript, new chat title, or inference request.
        var input = Draft;
        var command = input.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (string.Equals(command, "/cloud", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(command, "/config", StringComparison.OrdinalIgnoreCase))
        {
            Submitted(InteractionOutcome.Rejected);
            Status = "Not sent. Use Settings for account and configuration changes.";
            return;
        }
        if (string.Equals(command, "/debug", StringComparison.OrdinalIgnoreCase))
        {
            Submitted(InteractionOutcome.Rejected);
            Status = "Not sent. Task pane simulations are available only in the terminal.";
            return;
        }
        // Variants the older branches miss ("/C", "/context extra", "/D") never reach the model.
        if (command is { } c0 && c0.StartsWith('/') && c0 is not ("/d" or "/dev"))
        {
            Submitted(InteractionOutcome.Rejected);
            Status = "Not sent. Check the command and try again.";
            return;
        }
        if (command is "/d" or "/dev")
        {
            if (HasThumbnails || service is not IWorkspaceTurnSession)
            {
                Submitted(InteractionOutcome.Rejected);
                Status = "Development mode requires a text command without attachments.";
                return;
            }
            var path = input.TrimStart()[command.Length..].Trim();
            var original = Transcript;
            var generation = inventoryVersion;
            resolvingRepo = true;
            UpdateActions();
            (string Repo, string Prompt) dev;
            try { dev = await LocalAgent.DevelopmentAsync(path, lifetime); }
            catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException
                or System.ComponentModel.Win32Exception or System.Text.Json.JsonException or KeyNotFoundException
                or InvalidDataException or ArgumentException)
            {
                Submitted(error is OperationCanceledException ? InteractionOutcome.Cancelled : InteractionOutcome.Failed);
                if (original == Transcript && generation == inventoryVersion)
                    Status = "Cannot find a Cercano checkout. Try /d followed by its local folder.";
                return;
            }
            finally { resolvingRepo = false; UpdateActions(); }
            if (!CanSend || original != Transcript || generation != inventoryVersion || Draft != input || !ReferenceEquals(service, agent))
            {
                Submitted(InteractionOutcome.Superseded);
                return;
            }
            original.DevWorkDir = dev.Repo;
            input = dev.Prompt;
        }
        CloseProjectContext();
        var chat = selected ?? new ChatSummary(Guid.NewGuid().ToString(), input.Split('\n', 2)[0].Trim(), "", "");
        Submitted(InteractionOutcome.Sending);
        await RunTurns(service, chat, Transcript, input, scope, () =>
        {
            var taken = TakeImages();
            Draft = "";
            if (selected == null)
            {
                startedHere.Add(chat.Id);
                history = [chat, ..history];
                connectedStatus = $"{endpoint}  ·  {history.Count} chats";
                Query = "";
                Selected = chat;
            }
            return taken;
        }, restoreUnanswered);
    }

    private void RecordLocalActivity(string id, DateTimeOffset sentAt)
    {
        var current = history.FirstOrDefault(c => c.Id == id);
        if (current == null) return;
        var updated = current with { LastActivity = ChatActivity.Latest(current.LastActivity, sentAt) };
        if (updated == current) return;
        history = history.Select(c => c.Id == id ? updated : c).ToArray();
        var selectionUpdated = selected?.Id == id;
        if (selectionUpdated) selected = updated; // do not reload the transcript
        Changed(nameof(Chats));
        Changed(nameof(Sidebar));
        if (selectionUpdated) Changed(nameof(Selected));
    }

    // Runs one turn, then each staged prompt for the chat in order. The chat stays
    // in `active` across the hand-off so nothing else can start a concurrent send.
    private async Task RunTurns(ITurnSession service, ChatSummary chat, TranscriptRows rows, string input, InteractionScope scope,
        Func<(List<Agent.InlineImage> Images, List<SavedBlock>? Blocks)> take, Action? restoreUnanswered = null)
    {
        var reply = new Reply(rows, CancellationTokenSource.CreateLinkedTokenSource(lifetime), new TurnOutput(rows));
        active.Add(chat.Id, reply);
        try
        {
            WorkingChatChanged?.Invoke(chat.Id);
            while (true)
            {
                var (advance, tail) = await RunTurn(service, chat, reply, input, scope, take, restoreUnanswered);
                restoreUnanswered = null;
                // The agent reads the chat model when a turn starts. Let a confirmed choice
                // finish saving first; the request deadline bounds this wait.
                var waited = advance && CanDrain(chat.Id, service) && SavingSessionModel(chat.Id);
                if (waited) await sessionModelWrite!.Value.Done;
                var next = advance && CanDrain(chat.Id, service) ? Dequeue(chat.Id) : null;
                var finished = reply;
                if (next == null)
                {
                    // The queue was emptied while waiting: a stopped reply still needs its history check.
                    if (waited && !finished.Output.Completed) interrupted.Add(chat.Id);
                    RemoveActiveReply(chat.Id, finished);
                    await tail(true);
                    return;
                }
                reply = new Reply(rows, CancellationTokenSource.CreateLinkedTokenSource(lifetime), new TurnOutput(rows));
                active[chat.Id] = reply;
                finished.Stop.Dispose();
                _ = tail(false);
                input = next.Text;
                scope = next.Scope;
                take = () => ProjectImages(next.Text, next.Images);
            }
        }
        finally
        {
            if (ReferenceEquals(active.GetValueOrDefault(chat.Id), reply)) RemoveActiveReply(chat.Id, reply);
        }
    }

    private async Task<(bool Advance, Func<bool, Task> Tail)> RunTurn(ITurnSession service, ChatSummary chat, Reply reply,
        string input, InteractionScope scope, Func<(List<Agent.InlineImage> Images, List<SavedBlock>? Blocks)> take, Action? restoreUnanswered)
    {
        var rows = reply.Rows;
        var token = lifetime;
        var version = inventoryVersion;
        var recapRequest = new object();
        recapRequests[chat.Id] = recapRequest;
        var refreshRecap = false;
        var advance = false;
        var stop = reply.Stop;
        var output = reply.Output;
        // Terminal trailing working line for this turn only; ended in finally on
        // completion, stop, steer or error.
        var activity = new TurnActivity(TurnClock);
        rows.Activity = activity;
        var autoPreview = new AutoPreviewTurn(DateTime.UtcNow, activePreview);
        void AutoOpen(TranscriptRow row) => _ = AutoOpenReplyImages(chat, rows, row, autoPreview);
        output.AssistantCompleted += AutoOpen;
        var outcome = InteractionOutcome.Failed;
        var validationError = false;
        var modelTool = false;
        var accepted = false;
        var started = false;
        var autonomy = new AutonomyEvents();
        try
        {
            // Terminal parity: a genuine new turn sweeps finished task tabs first.
            SweepFinishedTaskTabs(chat.Id);
            var (images, blocks) = take();
            UpdateActions();
            rows.Append(new(Guid.NewGuid().ToString(), TranscriptKind.User, input, blocks, CreateImageOpener(this)));
            RecordLocalActivity(chat.Id, TurnClock?.Invoke() ?? DateTimeOffset.UtcNow);
            CrashReport.Mark(CrashStage.Sending);
            RecordInteraction(InteractionEvent.Dispatch, scope);
            var stream = service is IWorkspaceTurnSession workspace
                ? workspace.SendAsync(chat.Id, input, images, rows.DevWorkDir, stop.Token)
                : images.Count == 0 ? service.SendAsync(chat.Id, input, stop.Token)
                : ((IImageTurnSession)service).SendAsync(chat.Id, input, images, stop.Token);
            await foreach (var message in stream)
            {
                restoreUnanswered = null;
                // The agent is running the new turn, so whatever it asks from here on notifies again.
                var unmuted = !started && EndMute(chat.Id);
                started = true;
                if (IsSessionModelTool(message)) { modelTool = true; ForgetSessionModel(chat.Id); }
                var nativeApproval = message.PermissionRequired is { } prompt &&
                    RequestPermission(chat.Id, service, prompt, rows, stop.Token);
                if (message.RolloverOffered is { } offer)
                {
                    // Intercepted before the output: TurnOutput drops this payload today.
                    OfferRollover(chat.Id, offer.OfferId, offer.Reason, offer.HandoffPreview);
                    continue;
                }
                if (message.AuthenticationRequired is {} challenge && !message.BackgroundTurn &&
                    service is ITurnAuthSession { CanLogin: true } auth && challenge.ConversationId == chat.Id &&
                    !string.IsNullOrWhiteSpace(challenge.RequestId))
                {
                    UpdateAuth(chat.Id, auth, challenge, stop.Token);
                    continue;
                }
                if (message.FinalResponse is { ValidationErrors.Length: > 0 }) validationError = true;
                // The agent clears a recorded blocker when it accepts the user's message; a send
                // that never reached it leaves the run paused.
                if (!accepted) { accepted = true; EndPause(chat.Id, "You replied. The run is no longer paused here."); }
                if (unmuted) RefreshInputAttention();
                output.Apply(message, nativeApproval);
                ObserveAutonomy(chat.Id, service, rows, autonomy, message);
                activity.Observe(message);
                activity.Sync(output.RunningTools, output.StreamingText, active: true);
                // A prompt staged during dispatch gets the first-submit treatment once the
                // foreground is only polling task_wait; durable tasks keep running.
                if (output.WaitBlockedOnly && !stop.IsCancellationRequested && HasDrainableQueue(chat.Id)) Steer(reply);
            }
            outcome = stop.IsCancellationRequested ? InteractionOutcome.Cancelled
                : validationError ? InteractionOutcome.ValidationError
                : output.Completed ? InteractionOutcome.Completed : InteractionOutcome.Interrupted;
            if (!output.Completed) Interrupted();
            else
            {
                advance = true;
                refreshRecap = !stop.IsCancellationRequested;
                CrashReport.Mark(CrashStage.Finished);
            }
        }
        catch (Exception ex) when (ex is RpcException or OperationCanceledException or IOException or InvalidOperationException)
        {
            if (stop.IsCancellationRequested || ex is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
                outcome = InteractionOutcome.Cancelled;
            Interrupted(ex);
        }
        finally
        {
            RecordInteraction(InteractionEvent.DispatchOutcome, scope, outcome);
            if (modelTool) ForgetSessionModel(chat.Id);
            output.Finish();
            activity.End();
            if (ReferenceEquals(rows.Activity, activity)) rows.Activity = null;
            output.AssistantCompleted -= AutoOpen;
            // Terminal parity (chatDoneMsg / chatErrorMsg): the turn boundary also sweeps.
            SweepFinishedTaskTabs(chat.Id);
            ClearAuth(chat.Id);
            if (prompts.Remove(chat.Id)) RefreshInputAttention();
            if (!refreshRecap) ForgetRecapRequest(chat.Id, recapRequest);
        }
        return (advance, Tail);

        async Task Tail(bool last)
        {
            if (refreshRecap) await RefreshRecapAsync(service, chat.Id, recapRequest, version, token);
            // The agent names the chat after a debounced recap; read it again once that can land.
            if (last && refreshRecap) ScheduleLateTitleReads(service, chat.Id, version, token);
            // A normally completed turn asks the agent for one short follow-up prompt.
            if (last && refreshRecap && ReferenceEquals(agent, service) && Selected?.Id == chat.Id) StartSuggestionFetch();
            // Completed turns change context usage and may change effective models.
            if (refreshRecap && ReferenceEquals(agent, service)) _ = RefreshFooterAsync();
        }

        void Interrupted(Exception? error = null)
        {
            // Stop or steer with a staged prompt: the user chose to move on, so the
            // next prompt follows (terminal parity) instead of the recovery gate.
            if (reply.Advance && CanDrain(chat.Id, service))
            {
                advance = true;
                if (!reply.Silent) rows.Append(new(Guid.NewGuid().ToString(), TranscriptKind.Info,
                    "Stopped. Sending the next queued prompt."));
                return;
            }
            interrupted.Add(chat.Id);
            if (!stop.IsCancellationRequested) restoreUnanswered?.Invoke();
            rows.Append(new(Guid.NewGuid().ToString(), TranscriptKind.Warning, stop.IsCancellationRequested
                ? "Stop requested. Reopen the chat to check saved messages."
                : InterruptionNotice(error) + " Check saved messages before retrying. Nothing was resent."));
        }
    }

    private static string InterruptionNotice(Exception? error)
    {
        if (error is RpcException rpc)
        {
            // The Go runner currently returns this wrapper as Unknown. The suffix
            // can contain provider diagnostics and does not identify a safe cause.
            if (rpc.StatusCode == StatusCode.Unknown &&
                rpc.Status.Detail.StartsWith("tool loop error: ", StringComparison.Ordinal))
                return "The server's tool loop ended with an error.";

            // Hard shutdown can yield Unavailable; a trailerless HTTP/2 reset can
            // instead surface as Internal with a client-side protocol exception.
            if (rpc.StatusCode == StatusCode.Unavailable ||
                rpc.Status.DebugException is System.Net.Http.HttpProtocolException)
                return "Connection to the agent was interrupted.";
        }
        return "Reply interrupted.";
    }
}
