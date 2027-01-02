using Google.Protobuf;
using Grpc.Core;

namespace Cercano.Desktop;

/// <summary>What the strip above the composer shows about a plan running in its own chat.</summary>
public sealed record ExecutionNotice(string Heading, string Status, string? Detail, bool CanOpen, bool CanDismiss,
    Action OpenChat, Action DismissNotice)
{
    public bool HasDetail => Detail != null;
    public void Open() => OpenChat();
    public void Dismiss() => DismissNotice();
}

/// <summary>One accepted new-chat offer: its setup, then the observed activity of the chat it started.</summary>
internal sealed class ExecutionChat(string source, string title, Action<ExecutionChat> open, Action<ExecutionChat> dismiss)
{
    private enum Phase { Starting, NotStarted, Working, Paused, Idle, Finished, Unknown }
    private readonly Dictionary<string, string> requests = new(StringComparer.Ordinal); // open input requests, ID to kind
    private readonly AutonomyEvents autonomy = new();
    private Phase phase = Phase.Starting;
    private bool exited;
    private bool listedRequests;
    private string? message;

    internal string Source => source;
    internal string Title => title;
    internal string? Child { get; private set; }
    internal bool Dismissed { get; set; }
    internal bool InterruptWarned { get; set; }
    /// Found on the agent rather than started by this window.
    internal bool Restored { get; init; }
    /// The agent cannot verify who owns the run, so nobody can continue it here.
    internal bool ViewOnly { get; set; }
    /// The current reply's events since the last saved reply, and where they are shown.
    internal List<Agent.StreamProcessResponse> Live { get; } = [];
    internal TranscriptRows? LiveRows { get; set; }
    internal TurnOutput? Output { get; set; }
    internal TurnActivity? Activity { get; set; }
    internal bool Replying => Child != null && phase == Phase.Working;
    /// Helpers can still be waiting for an answer after the run itself ended.
    internal bool Finished => phase == Phase.Finished && requests.Count == 0;
    /// Whether the run is known to be paused; null when the observed events do not say.
    internal bool? Paused => phase switch { Phase.Paused => true, Phase.Working or Phase.Finished => false, _ => null };
    internal bool Working => Child != null && phase is Phase.Working or Phase.Unknown || requests.Count != 0;
    internal string[] RequestKinds => requests.Values.ToArray();
    /// IDs of the open requests; null until the agent has listed them on this connection.
    internal string[]? OpenRequests => listedRequests ? requests.Keys.ToArray() : null;
    /// The turn of the last observed event.
    internal (string Epoch, ulong Generation)? Turn { get; set; }
    internal bool NeedsInput => Child != null && (requests.Count != 0 || phase == Phase.Paused);

    internal void Fail(string reason) => (phase, message) = (Phase.NotStarted, reason);

    internal void Started(string child, string? warning) => (Child, phase, message) = (child, Phase.Working, warning);

    internal void Restore(string child) => (Child, phase) = (child, Phase.Unknown);

    internal void Lost()
    {
        requests.Clear();
        listedRequests = false;
        if (phase is Phase.Working or Phase.Paused) phase = Phase.Unknown;
    }

    /// Folds one observed event. True when a reply ended, so saved messages are worth reading again.
    internal bool Observe(Agent.StreamProcessResponse update)
    {
        if (update.InputRequests is { } state)
        {
            if (state.ConversationId != Child) return false;
            if (state.Snapshot)
            {
                requests.Clear();
                listedRequests = true;
            }
            foreach (var request in state.Opened)
                if (request.Id.Length != 0) requests[request.Id] = request.Kind;
            requests.Remove(state.ClosedId);
            return false;
        }
        var change = autonomy.Observe(update).Change;
        if (update.FinalResponse is { } final)
        {
            message = final.Notice.Length != 0 ? HostEnvelope.Visible(final.Notice) : null;
            if (phase != Phase.Paused) phase = exited ? Phase.Finished : Phase.Idle;
            return true;
        }
        // Progress and permission events do not show that a reply is running.
        if (update.RouteSelected != null || update.TokenDelta != null || update.ToolUseStart != null ||
            update.ToolExecStart != null || update.ToolExecComplete != null)
        {
            // A paused run's own reply still has text to finish; only a new turn or tool resumes it.
            if (phase != Phase.Paused || update.RouteSelected != null || update.ToolUseStart != null)
            {
                if (phase != Phase.Working) message = null;
                phase = Phase.Working;
            }
        }
        if (change == AutonomyEvents.Change.Paused) phase = Phase.Paused;
        if (change == AutonomyEvents.Change.Ended) exited = true;
        return false;
    }

    /// The strip for one of the two chats. ownTurn: this window runs the child's current reply itself.
    internal ExecutionNotice Notice(bool inChild, bool ownTurn, bool canAnswer = false)
    {
        var approval = requests.ContainsValue("permission");
        var status = phase switch
        {
            Phase.Starting => "Setting up the new chat… Large repositories can take a few minutes.",
            Phase.NotStarted => "Not started",
            _ when approval => "Waiting for approval",
            _ when requests.Count != 0 => "Waiting for your reply",
            Phase.Paused => "Paused. Waiting for your reply",
            Phase.Working => "Working",
            Phase.Idle => "Reply finished",
            Phase.Finished => "Autonomous run ended",
            _ => "Activity unknown. Open the chat to check"
        };
        if (Restored && phase == Phase.Unknown && requests.Count == 0) status = "Autonomous run not finished. No reply seen running";
        var detail = message;
        if (ViewOnly) detail = "View only. This agent cannot verify who owns this run.";
        else if (approval && canAnswer) detail = inChild ? null : "Open the chat to answer.";
        else if (approval && !ownTurn)
            detail = "This window cannot answer that request directly. " + (inChild ? "Send" : "Open the chat and send") +
                " a message to take over the run. That stops the waiting step, and later approvals appear here.";
        else if (inChild && !ownTurn && phase == Phase.Working && requests.Count == 0)
            detail ??= "Sending a message now interrupts the running reply.";
        return new(inChild ? "Executing an approved plan" : $"New chat: {title}", status, detail, !inChild && Child != null,
            (!ViewOnly || phase == Phase.Finished) &&
                (phase is Phase.NotStarted or Phase.Idle or Phase.Finished || phase == Phase.Unknown && requests.Count == 0), Open, Dismiss);
    }

    private void Open() => open(this);
    private void Dismiss() => dismiss(this);
}

public sealed partial class WorkspaceViewModel
{
    private readonly List<ExecutionChat> executions = [];

    /// The selected chat's own execution, or the latest one started from it.
    public ExecutionNotice? CurrentExecution => selected is { } chat && ExecutionFor(chat.Id) is { } run
        ? run.Notice(run.Child == chat.Id, run.Child != null && active.ContainsKey(run.Child),
            run.Child != null && CanAnswerHere(run.Child)) : null;

    private ExecutionChat? ExecutionFor(string id) =>
        executions.LastOrDefault(e => e.Child == id) ?? executions.LastOrDefault(e => e.Source == id);

    private bool ExecutionWorking(string id) => executions.Any(e => e.Child == id && e.Replying);

    private bool ExecutionNeedsInput(ExecutionChat run) => run.NeedsInput && !active.ContainsKey(run.Child!);

    // The first send would silently stop a reply running outside this window, so it only warns.
    private bool WarnBeforeInterrupting()
    {
        if (selected is not { } chat || active.ContainsKey(chat.Id) || Draft.TrimStart().StartsWith('/') ||
            executions.LastOrDefault(e => e.Child == chat.Id) is not { Working: true, InterruptWarned: false } run ||
            run.Restored && !run.Replying && listedPauses.Contains(chat.Id)) return false; // a paused run is waiting for this message
        run.InterruptWarned = true;
        Status = "Not sent. A reply may still be running here, and sending now interrupts it. Send again to continue.";
        return true;
    }

    private void ExecutionChanged()
    {
        Changed(nameof(CurrentExecution));
        RefreshInputAttention();
    }

    private void OpenExecution(ExecutionChat run)
    {
        if (ChangingChat || run.Child is not { } child) return;
        OpenChat(history.FirstOrDefault(c => c.Id == child) ?? new(child, run.Title, "", ""));
    }

    private void DismissExecution(ExecutionChat run)
    {
        run.Dismissed = true;
        executions.Remove(run);
        ExecutionChanged();
    }

    // Consumes the shown prompt and sends one request. restore() brings the ordinary choices back,
    // without the new-chat option, only when the agent confirmed that nothing was started.
    private async Task StartNewChat(ToolPrompt shown, NewChatOffer offer, string chat, string tool, string prompt,
        ByteString proof, ITurnSession sender, INewChatSession starter, CancellationToken turn, Action restore)
    {
        if (Viewing || ChangingChat || sender.PinnedConversation != chat || !ReferenceEquals(sender, agent) || !ReferenceEquals(CurrentPrompt, shown) ||
            turn.IsCancellationRequested || !Owns(chat)) return;
        prompts.Remove(chat);
        executions.RemoveAll(e => e.Source == chat && e.Child == null); // an earlier attempt that never started
        var run = new ExecutionChat(chat, offer.Title, OpenExecution, DismissExecution);
        executions.Add(run);
        UpdateActions();
        ExecutionChanged();
        var token = lifetime;
        Agent.ExecuteInNewChatResponse reply;
        try
        {
            // Not the turn's token: stopping the parent must not lose track of a chat being created.
            reply = await starter.ExecuteInNewChatAsync(chat, tool, prompt, proof, offer.Wire.Destination, token);
        }
        catch (RpcException ex) when (ex.StatusCode is StatusCode.Unimplemented or StatusCode.FailedPrecondition)
        {
            run.Fail(ex.StatusCode == StatusCode.Unimplemented
                ? "This agent does not support new chats for plans. Nothing was started."
                : "The offer is no longer available. Nothing was started.");
            restore();
            ExecutionChanged();
            return;
        }
        catch (Exception ex) when (ex is RpcException or OperationCanceledException or IOException or InvalidOperationException)
        {
            run.Fail("Could not confirm whether the new chat started. The request was not sent again. Check the chat list before starting this plan.");
            ExecutionChanged();
            if (ReferenceEquals(agent, sender)) await RefreshMetadataAsync();
            return;
        }
        if (token.IsCancellationRequested || !OwnsTurn(chat, sender)) return;
        if (!reply.Ok)
        {
            var reason = reply.Error.Length != 0 ? reply.Error : "The agent gave no reason.";
            run.Fail(reason + (reply.RetainedPath.Length != 0 ? $" Folder kept: {reply.RetainedPath}" : ""));
            ExecutionChanged();
            return;
        }
        if (string.IsNullOrWhiteSpace(reply.NewConversationId) || reply.NewConversationId == chat)
        {
            run.Fail("The agent reported a new chat but did not identify it. Check the chat list before starting this plan.");
            ExecutionChanged();
            await RefreshMetadataAsync();
            return;
        }
        var child = reply.NewConversationId;
        run.Started(child, offer.Wire.Equals(reply.Destination) ? null
            : "The agent reported a different destination from the one you approved. Open the chat to check it.");
        startedHere.Add(child);
        if (history.All(c => c.Id != child))
        {
            var project = history.FirstOrDefault(c => c.Id == chat)?.Project ?? "";
            history = [new(child, offer.Title, project, "", TurnClock?.Invoke() ?? DateTimeOffset.UtcNow), ..history];
            var before = connectedStatus;
            connectedStatus = $"{endpoint}  ·  {history.Count} chats";
            if (status == before) Status = connectedStatus;
            Changed(nameof(Chats));
            Changed(nameof(Sidebar));
        }
        ExecutionChanged();
        WorkingChatChanged?.Invoke(child);
        IAgentSession session;
        try { session = await starter.OpenStartedChatAsync(child, token); }
        catch (Exception ex) when (ex is RpcException or OperationCanceledException or IOException or InvalidOperationException)
        {
            run.Lost(); // It keeps running; Resume chat attaches later.
            ExecutionChanged();
            WorkingChatChanged?.Invoke(child);
            return;
        }
        if (!ReferenceEquals(session, starter))
        {
            if (token.IsCancellationRequested || OwnerId == null || OwnerId == child || !retained.TryAdd(child, session))
            {
                session.Dispose();
                return;
            }
            _ = WatchControlAsync(session);
            if (session is AgentSession owned) _ = WatchQuestionsAsync(owned);
            // Opened while connecting: bind it now, as selecting it would.
            if (selected?.Id == child) SelectChat(selected, reload: true);
        }
        if (session is INewChatSession watcher) _ = FollowExecution(run, child, watcher, token);
    }

    private async Task FollowExecution(ExecutionChat run, string child, INewChatSession session, CancellationToken token)
    {
        void OwnTurnChanged(string id) { if (id == child) ExecutionChanged(); }
        WorkingChatChanged += OwnTurnChanged;
        try { await WatchExecution(run, child, session, token); }
        finally
        {
            WorkingChatChanged -= OwnTurnChanged;
            EndExecutionOutput(run);
        }
    }

    private bool Watching(ExecutionChat run, string child, INewChatSession session, CancellationToken token) =>
        !run.Dismissed && !token.IsCancellationRequested && session is IAgentSession owner && IsLiveOwner(owner) &&
        (ReferenceEquals(agent, session) || ReferenceEquals(retained.GetValueOrDefault(child), session));

    private async Task WatchExecution(ExecutionChat run, string child, INewChatSession session, CancellationToken token)
    {
        Agent.StreamProcessResponse? last = null;
        for (var failures = 0; ;)
        {
            try
            {
                await foreach (var update in session.WatchChatAsync(child, last, token))
                {
                    if (!Watching(run, child, session, token)) return;
                    if (update.EventSequence != 0) { last = update; failures = 0; }
                    var before = run.Notice(false, false);
                    var needed = run.NeedsInput;
                    var paused = run.Paused;
                    var working = ExecutionWorking(child);
                    var unmuted = EndMuteOnNewTurn(run, child, update);
                    var replied = run.Observe(update);
                    if (paused == true && run.Paused == false) unmuted |= EndMute(child);
                    ObserveExecutionOutput(run, child, update);
                    if (working != ExecutionWorking(child)) WorkingChatChanged?.Invoke(child);
                    // Observed pauses, resumes and exits are newer than any chat list already requested.
                    var listed = run.Paused is { } now && now != paused && DropListedPause(child);
                    if (!needed && ExecutionNeedsInput(run) && !inputAttention.Contains(child)) AlertFor(child);
                    if (update.InputRequests != null || listed || unmuted || needed != run.NeedsInput || before != run.Notice(false, false)) ExecutionChanged();
                    if (replied) await ReloadExecution(child);
                    if (run.Finished) return;
                }
            }
            catch (Exception ex) when (ex is RpcException or OperationCanceledException or IOException or InvalidOperationException) { }
            if (!Watching(run, child, session, token)) return;
            EndExecutionOutput(run);
            var wasWorking = run.Working;
            run.Lost();
            if (wasWorking != run.Working) WorkingChatChanged?.Invoke(child);
            ExecutionChanged();
            // Watching is read-only, so reconnecting cannot repeat any work.
            if (++failures > 3) return;
            try { await MetadataDelay(TimeSpan.FromSeconds(failures), token); }
            catch (OperationCanceledException) { return; }
        }
    }

    // The agent runs this reply, so its messages reach the open chat only by reading them again.
    private async Task ReloadExecution(string child)
    {
        if (selected?.Id != child || active.ContainsKey(child)) return;
        if (reading != null) await HistoryLoaded;
        if (selected?.Id != child || active.ContainsKey(child) || reading != null || agent == null ||
            lifetime.IsCancellationRequested) return;
        HistoryLoaded = ReadAsync(agent, child, new TranscriptRows
        {
            ScrollBookmark = Transcript.ScrollBookmark, DevWorkDir = Transcript.DevWorkDir,
            ExpandedToolGroups = new(Transcript.ExpandedToolGroups, StringComparer.Ordinal)
        }, stage: true);
        UpdateActions();
        await HistoryLoaded;
    }
}
