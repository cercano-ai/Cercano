using Grpc.Core;

namespace Cercano.Desktop;

public sealed partial class WorkspaceViewModel
{
    private sealed record Reply(TranscriptRows Rows, CancellationTokenSource Stop);
    private readonly Dictionary<string, Reply> active = new();
    private readonly HashSet<string> startedHere = new();
    private readonly HashSet<string> interrupted = new();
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
    }

    public void Stop()
    {
        if (CanStop && selected != null && active.TryGetValue(selected.Id, out var reply)) reply.Stop.Cancel();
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
        var rows = Transcript;
        var token = lifetime;
        var version = inventoryVersion;
        var recapRequest = new object();
        recapRequests[chat.Id] = recapRequest;
        var refreshRecap = false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        active.Add(chat.Id, new(rows, stop));
        var output = new TurnOutput(rows);
        try
        {
            var (images, blocks) = TakeImages();
            Draft = "";
            if (selected == null)
            {
                startedHere.Add(chat.Id);
                history = [chat, ..history];
                connectedStatus = $"{endpoint}  ·  {history.Count} chats";
                Query = "";
                Selected = chat;
            }
            UpdateActions();
            rows.Append(new(Guid.NewGuid().ToString(), TranscriptKind.User, input, blocks, CreateImageOpener(this)));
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
            }
            if (!output.Completed) Interrupted();
            else
            {
                refreshRecap = !stop.IsCancellationRequested;
                CrashReport.Mark(CrashStage.Finished);
            }
        }
        catch (Exception ex) when (ex is RpcException or OperationCanceledException or IOException or InvalidOperationException)
        {
            Interrupted();
        }
        finally
        {
            output.Finish();
            ClearAuth(chat.Id);
            prompts.Remove(chat.Id);
            active.Remove(chat.Id);
            if (!refreshRecap) ForgetRecapRequest(chat.Id, recapRequest);
            UpdateActions();
        }

        if (refreshRecap) await RefreshRecapAsync(service, chat.Id, recapRequest, version, token);
        // A normally completed turn asks the agent for one short follow-up prompt.
        if (refreshRecap && ReferenceEquals(agent, service) && Selected?.Id == chat.Id) StartSuggestionFetch();
        // Completed turns change context usage and may change effective models.
        if (refreshRecap && ReferenceEquals(agent, service)) _ = RefreshFooterAsync();

        void Interrupted()
        {
            interrupted.Add(chat.Id);
            rows.Append(new(Guid.NewGuid().ToString(), TranscriptKind.Warning, stop.IsCancellationRequested
                ? "Stop requested. Reopen the chat to check saved messages."
                : "Reply interrupted. Check saved messages before retrying. Nothing was resent."));
        }
    }
}
