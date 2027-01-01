using Grpc.Core;

namespace Cercano.Desktop;

// A plan running in its own chat: its live messages, and finding it again after a restart.
public sealed partial class WorkspaceViewModel
{
    // The agent's own first message in a chat started from an approved plan. Nobody else can write a system message.
    private const string PlanRunMarker = "<host:execute-approved-plan/>";
    private readonly HashSet<string> planRuns = new(StringComparer.Ordinal);

    // An agent that cannot verify a run's owner refuses to continue it; do not offer to.
    private bool ViewOnlyRun(string? id) => id != null && executions.Any(e => e.Child == id && e.ViewOnly && !e.Finished);

    private void NotePlanRun(string id, HistoryPage page)
    {
        if (!page.Turns.Any(t => t.Role == "system" && t.Content.StartsWith(PlanRunMarker, StringComparison.Ordinal))) return;
        planRuns.Add(id);
        // The chat's mode can arrive before its messages.
        if (agent is ITurnSession { PinnedConversation: not null }) return;
        foreach (var run in executions.Where(e => e.Child == id && e.Restored)) run.ViewOnly = true;
    }

    private readonly HashSet<string> drivenHere = new(StringComparer.Ordinal); // chats this window ran a reply in

    private void ObserveExecutionOutput(ExecutionChat run, string child, Agent.StreamProcessResponse update)
    {
        if (update.EventSequence == 0 || update.PermissionRequired != null) return;
        if (run.Live.Count != 0 && (run.Live[^1].TurnGeneration != update.TurnGeneration || run.Live[^1].TurnEpoch != update.TurnEpoch))
        {
            EndExecutionOutput(run);
            run.Live.Clear();
        }
        if (update.FinalResponse != null) run.Live.Clear(); // saved now; the open chat reads it again
        else run.Live.Add(update);
        // A step already shown from saved messages arrived again. Read the chat again rather than show it twice.
        if (run.Output != null && ReferenceEquals(run.LiveRows, Transcript) && update.ToolUseStart is { } call &&
            HasToolRow(Transcript, call.ToolUseId))
        {
            EndExecutionOutput(run);
            _ = ReloadExecution(child);
            return;
        }
        if (run.Output == null && update.FinalResponse == null && selected?.Id == child && reading == null &&
            !active.ContainsKey(child)) ShowExecution(child, Transcript);
        else ApplyExecution(run, child, update);
        if (update.FinalResponse != null) EndExecutionOutput(run);
    }

    // Attaching replays the reply from its start, so its first events can repeat saved steps. Until the replay
    // reaches the last saved call, hold back text that a saved message already begins with.
    private static bool Replaying(ExecutionChat run, TranscriptRows rows, HashSet<string> saved, int next)
    {
        string? last = null;
        for (var i = rows.Count - 1; i >= 0 && last == null; i--) last = rows[i].ToolUseId;
        if (last == null || run.Live.Any(e => e.ToolUseStart?.ToolUseId == last)) return false;
        var rest = run.Live.Skip(next).ToArray();
        if (rest.Any(e => e.ToolUseStart is { } start && !saved.Contains(start.ToolUseId))) return false;
        var text = string.Concat(rest.Select(e => e.TokenDelta?.Content)).Trim();
        if (text.Length == 0) return true;
        for (var i = 0; i < rows.Count; i++)
            if (rows[i].Kind == TranscriptKind.Assistant && rows[i].Text.Trim().StartsWith(text, StringComparison.Ordinal)) return true;
        return false;
    }

    private static bool SavedAfterLastCall(TranscriptRows rows)
    {
        for (var i = rows.Count - 1; i >= 0 && rows[i].ToolUseId == null; i--)
            if (rows[i].Kind == TranscriptKind.Assistant) return true;
        return false;
    }

    private static bool HasToolRow(TranscriptRows rows, string tool)
    {
        for (var i = rows.Count - 1; i >= 0; i--)
            if (rows[i].ToolUseId == tool) return true;
        return false;
    }

    private void ApplyExecution(ExecutionChat run, string child, Agent.StreamProcessResponse update)
    {
        if (run.Output is not { } output || !ReferenceEquals(run.LiveRows, Transcript) || active.ContainsKey(child)) return;
        output.Apply(update);
        run.Activity!.Observe(update);
        run.Activity.Sync(output.RunningTools, output.StreamingText, active: true);
    }

    // Shows the unsaved part of a running reply after its saved messages.
    private void ShowExecution(string id, TranscriptRows rows)
    {
        if (active.ContainsKey(id) || !ReferenceEquals(rows, Transcript) ||
            executions.LastOrDefault(e => e.Child == id) is not { Live.Count: > 0 } run) return;
        EndExecutionOutput(run);
        var saved = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
            if (rows[i].ToolUseId is { } tool) saved.Add(tool);
        // The agent saves a step's text and calls together, so its last saved call marks what is already shown.
        var next = run.Live.FindLastIndex(e => e.ToolUseStart is { } start && saved.Contains(start.ToolUseId)) + 1;
        if (Replaying(run, rows, saved, next)) return;
        // A saved message after the last saved call is the step that closed it, so that step's live events are
        // saved too. Only a later turn of the run (a new route) is unsaved. A replay of a finished reply has no end.
        if (next != 0 && SavedAfterLastCall(rows))
        {
            var turn = run.Live.FindIndex(next, e => e.RouteSelected != null);
            if (turn < 0) return;
            next = turn;
        }
        run.LiveRows = rows;
        run.Output = new(rows);
        run.Activity = rows.Activity = new(TurnClock);
        foreach (var update in run.Live.Skip(next))
        {
            var tool = update.ToolUseStart?.ToolUseId ?? update.ToolExecStart?.ToolUseId ?? update.ToolExecComplete?.ToolUseId;
            if (tool == null || !saved.Contains(tool)) ApplyExecution(run, id, update);
        }
    }

    private static void EndExecutionOutput(ExecutionChat run)
    {
        run.Output?.Finish();
        run.Activity?.End();
        if (run.LiveRows is { } rows && ReferenceEquals(rows.Activity, run.Activity)) rows.Activity = null;
        (run.Output, run.LiveRows, run.Activity) = (null, null, null);
    }

    private async Task RestoreExecutionAsync(IAgentSession session, string id)
    {
        if (Viewing || session is not (INewChatSession and ISessionProfileSession source) || active.ContainsKey(id) ||
            executions.Any(e => e.Child == id) || OwnerId is { } pin && pin != id) return;
        try
        {
            if ((await source.ReadProfileAsync(id, lifetime)).Active == "autonomous") RestoreExecution(session, id);
        }
        catch (Exception e) when (e is RpcException or IOException or InvalidOperationException or OperationCanceledException or NotSupportedException) { }
    }

    // An unfinished autonomous run is durable, so after a restart it is found by its mode. Only watches it.
    private void RestoreExecution(object source, string id)
    {
        if (Viewing || source is not INewChatSession session || active.ContainsKey(id) || executions.Any(e => e.Child == id) ||
            source is ITurnSession { PinnedConversation: { } pin } && pin != id) return;
        // A run this window drives itself is not a restored one.
        if (startedHere.Contains(id) || drivenHere.Contains(id)) return;
        var run = new ExecutionChat(id, history.FirstOrDefault(c => c.Id == id)?.Title ?? "", OpenExecution, DismissExecution)
            { Restored = true, ViewOnly = source is not ITurnSession { PinnedConversation: not null } && planRuns.Contains(id) };
        if (!Watching(run, id, session, lifetime)) return;
        run.Restore(id);
        executions.Add(run);
        ExecutionChanged();
        _ = FollowExecution(run, id, session, lifetime);
    }
}
