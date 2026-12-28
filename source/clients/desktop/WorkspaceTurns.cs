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
    // Wall clock for the trailing working line; tests substitute a manual clock.
    internal Func<DateTimeOffset>? TurnClock { get; set; }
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
    public bool CanSend => !ChangingChat && !resolvingRepo && (ContextCommand
        ? MainVisible && !Viewing && !openingContext && !CanStop && !lifetime.IsCancellationRequested && PickProjectContext != null
        : LocalCommand ? MainVisible && !Viewing && !lifetime.IsCancellationRequested
        : MainVisible && agent is ITurnSession service && !lifetime.IsCancellationRequested &&
        (!HasThumbnails || service is IImageTurnSession && !imagesTooLarge) &&
        !string.IsNullOrWhiteSpace(Draft) && !CanStop && reading == null &&
        (selected == null ? service.PinnedConversation == null :
            Owns(selected.Id) && !interrupted.Contains(selected.Id)));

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
        Changed(nameof(ShowRestartWithUpdate));
        Changed(nameof(CanRestartWithUpdate));
        Changed(nameof(CanResumeChat));
        Changed(nameof(ChatAction));
        Changed(nameof(WorkingFolder));
        Changed(nameof(ProfileLabel));
        Changed(nameof(HasProfile));
        Changed(nameof(PlanMenuLabel));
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
        reply.Advance = QueueCount(selected.Id) != 0;
        reply.Stop.Cancel();
    }

    public async Task Send()
    {
        if (!CanSend) return;
        if (LocalCommand) { await RunLocalCommand(); return; }
        if (Draft.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() == "/c")
        {
            if (!HasThumbnails && OpenContextSettings != null && Draft.Trim() == "/c")
            {
                Draft = "";
                OpenContextSettings();
            }
            else Status = "Use /c without arguments to open Context settings.";
            return;
        }
        if (string.Equals(Draft.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(), "/setup", StringComparison.OrdinalIgnoreCase))
        {
            if (!HasThumbnails && OpenSetup != null && Draft.Trim().Equals("/setup", StringComparison.OrdinalIgnoreCase))
            {
                Draft = "";
                OpenSetup();
            }
            else Status = "Use /setup without arguments to review processing settings.";
            return;
        }
        if (ContextCommand) { await OpenProjectContext(); return; }
        if (agent is not ITurnSession service) return;
        // These terminal commands can carry credentials. Never put their arguments
        // in the transcript, new chat title, or inference request.
        var input = Draft;
        var command = input.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (string.Equals(command, "/cloud", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(command, "/config", StringComparison.OrdinalIgnoreCase))
        {
            Status = "Not sent. Use Settings for account and configuration changes.";
            return;
        }
        if (string.Equals(command, "/debug", StringComparison.OrdinalIgnoreCase))
        {
            Status = "Not sent. Task pane simulations are available only in the terminal.";
            return;
        }
        // Variants the older branches miss ("/C", "/context extra", "/D") never reach the model.
        if (command is { } c0 && c0.StartsWith('/') && c0 is not ("/d" or "/dev"))
        {
            Status = "Not sent. Check the command and try again.";
            return;
        }
        if (command is "/d" or "/dev")
        {
            if (HasThumbnails || service is not IWorkspaceTurnSession)
            {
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
                if (original == Transcript && generation == inventoryVersion)
                    Status = "Cannot find a Cercano checkout. Try /d followed by its local folder.";
                return;
            }
            finally { resolvingRepo = false; UpdateActions(); }
            if (!CanSend || original != Transcript || generation != inventoryVersion || Draft != input || !ReferenceEquals(service, agent)) return;
            original.DevWorkDir = dev.Repo;
            input = dev.Prompt;
        }
        CloseProjectContext();
        var chat = selected ?? new ChatSummary(Guid.NewGuid().ToString(), input.Split('\n', 2)[0].Trim(), "", "");
        await RunTurns(service, chat, Transcript, input, () =>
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
        });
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
    private async Task RunTurns(ITurnSession service, ChatSummary chat, TranscriptRows rows, string input,
        Func<(List<Agent.InlineImage> Images, List<SavedBlock>? Blocks)> take)
    {
        var reply = new Reply(rows, CancellationTokenSource.CreateLinkedTokenSource(lifetime), new TurnOutput(rows));
        active.Add(chat.Id, reply);
        try
        {
            while (true)
            {
                var (advance, tail) = await RunTurn(service, chat, reply, input, take);
                var next = advance && CanDrain(chat.Id, service) ? Dequeue(chat.Id) : null;
                var finished = reply;
                if (next == null)
                {
                    active.Remove(chat.Id);
                    finished.Stop.Dispose();
                    UpdateActions();
                    await tail(true);
                    return;
                }
                reply = new Reply(rows, CancellationTokenSource.CreateLinkedTokenSource(lifetime), new TurnOutput(rows));
                active[chat.Id] = reply;
                finished.Stop.Dispose();
                _ = tail(false);
                input = next.Text;
                take = () => ProjectImages(next.Text, next.Images);
            }
        }
        finally
        {
            if (ReferenceEquals(active.GetValueOrDefault(chat.Id), reply))
            {
                active.Remove(chat.Id);
                reply.Stop.Dispose();
                UpdateActions();
            }
        }
    }

    private async Task<(bool Advance, Func<bool, Task> Tail)> RunTurn(ITurnSession service, ChatSummary chat, Reply reply,
        string input, Func<(List<Agent.InlineImage> Images, List<SavedBlock>? Blocks)> take)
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
        try
        {
            // Terminal parity: a genuine new turn sweeps finished task tabs first.
            SweepFinishedTaskTabs(chat.Id);
            var (images, blocks) = take();
            UpdateActions();
            rows.Append(new(Guid.NewGuid().ToString(), TranscriptKind.User, input, blocks, CreateImageOpener(this)));
            RecordLocalActivity(chat.Id, TurnClock?.Invoke() ?? DateTimeOffset.UtcNow);
            CrashReport.Mark(CrashStage.Sending);
            var stream = service is IWorkspaceTurnSession workspace
                ? workspace.SendAsync(chat.Id, input, images, rows.DevWorkDir, stop.Token)
                : images.Count == 0 ? service.SendAsync(chat.Id, input, stop.Token)
                : ((IImageTurnSession)service).SendAsync(chat.Id, input, images, stop.Token);
            await foreach (var message in stream)
            {
                if (message.PermissionRequired is { } prompt)
                    RequestPermission(chat.Id, service, prompt, rows, stop.Token);
                else if (message.RolloverOffered is { } offer)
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
                output.Apply(message);
                activity.Observe(message);
                activity.Sync(output.RunningTools, output.StreamingText, active: true);
                // A prompt staged during dispatch gets the first-submit treatment once the
                // foreground is only polling task_wait; durable tasks keep running.
                if (output.WaitBlockedOnly && !stop.IsCancellationRequested && QueueCount(chat.Id) != 0) Steer(reply);
            }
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
            Interrupted(ex);
        }
        finally
        {
            output.Finish();
            activity.End();
            if (ReferenceEquals(rows.Activity, activity)) rows.Activity = null;
            output.AssistantCompleted -= AutoOpen;
            // Terminal parity (chatDoneMsg / chatErrorMsg): the turn boundary also sweeps.
            SweepFinishedTaskTabs(chat.Id);
            ClearAuth(chat.Id);
            prompts.Remove(chat.Id);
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
