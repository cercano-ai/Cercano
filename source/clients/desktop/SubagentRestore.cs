using Grpc.Core;

namespace Cercano.Desktop;

/// <summary>Read-only child transcript for restoring a non-task sub-agent tab
/// on chat resume. Uses the side-effect-free stored-turn read
/// (GetConversationTurns) rather than ResumeConversation, which would load the
/// child into the agent session.</summary>
public interface ISubagentTranscripts
{
    Task<IReadOnlyList<Agent.ContextTurn>> ReadChildTurnsAsync(string parent, string child, CancellationToken token);
}

public sealed partial class AgentSession : ISubagentTranscripts
{
    public async Task<IReadOnlyList<Agent.ContextTurn>> ReadChildTurnsAsync(string parent, string child, CancellationToken token)
    {
        if (viewer || pin != null && pin.Conversation != parent) throw new InvalidOperationException();
        ArgumentException.ThrowIfNullOrWhiteSpace(parent);
        ArgumentException.ThrowIfNullOrWhiteSpace(child);
        if (child == parent) throw new InvalidOperationException();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        return (await client.GetConversationTurnsAsync(new() { ConversationId = child },
            deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: request.Token)).Turns;
    }
}

public sealed partial class WorkspaceViewModel
{
    private static readonly TimeSpan RestoreBudget = TimeSpan.FromSeconds(5);

    // Terminal parity (cli/internal/ui/task_subscription.go terminalSuite).
    internal static bool TerminalSuite(string task, string status) =>
        task.StartsWith("suite_", StringComparison.Ordinal) && TerminalTaskStatus(status);

    // Terminal parity (model.go restoreSubAgentTabs), run once per feed start on
    // a chat this session owns, before the task subscription opens. It never
    // changes the selected chat or the active tab. A failed or empty list
    // restores nothing and the feed proceeds. Terminal task children and
    // terminal suites stay closed history; dismissed children are filtered by
    // the agent. Task children are hydrated once from their saved task messages
    // (parent/task/child) before the subscription opens; progress then arrives
    // through the subscription (cursor 0), so nothing is duplicated. Non-task children are
    // hydrated from stored turns and kept only when substantive.
    private async Task RestoreChildTabsAsync(ISubagentVisibilitySession visibility, string parent,
        CancellationTokenSource request)
    {
        bool Current() => !request.IsCancellationRequested && request == taskRead && selected?.Id == parent &&
            ReferenceEquals(agent, visibility);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
        budget.CancelAfter(RestoreBudget);
        IReadOnlyList<Agent.SubAgentConversation> children;
        try { children = await visibility.ListAsync(parent, budget.Token); }
        catch (Exception e) when (e is RpcException or IOException or OperationCanceledException or InvalidOperationException or ArgumentException)
        { return; }
        var restored = false;
        foreach (var child in children)
        {
            if (!Current()) return;
            if (child == null || string.IsNullOrWhiteSpace(child.Id) || child.Id == parent || child.ParentId != parent ||
                tasks.Values.Any(t => t.Child == child.Id)) continue;
            if (child.TaskId.Length != 0)
            {
                if (TerminalSuite(child.TaskId, child.TaskStatus) || TerminalTaskStatus(child.TaskStatus) ||
                    tasks.ContainsKey(child.TaskId)) continue;
                // Saved messages are read once here, before the subscription opens, so
                // live progress (cursor 0) only ever appends after them. A failed or
                // empty read leaves the tab blank for the snapshot's kickoff card.
                var saved = NewTaskRows();
                if (visibility is ITaskMessages messages)
                {
                    Agent.GetTaskMessagesResponse? result = null;
                    try { result = await messages.ReadTaskMessagesAsync(parent, child.TaskId, child.Id, budget.Token); }
                    catch (Exception e) when (e is RpcException or IOException or OperationCanceledException or InvalidOperationException or ArgumentException)
                    { }
                    if (!Current()) return;
                    if (tasks.ContainsKey(child.TaskId) || tasks.Values.Any(t => t.Child == child.Id)) continue;
                    AppendSavedMessages(saved, result);
                }
                var tab = CreateTaskTab(parent, child.TaskId, child.Id, saved, hasTask: true);
                tab.Status = child.TaskStatus;
                // Hydration keeps the saved transcript, not the explicit reopen exemption.
                tab.Saved = true;
                tab.StopParent = null; // only an authoritative live snapshot grants stop.
                tab.Label = $"Task {tab.Number} · {(child.TaskStatus.Length != 0 ? child.TaskStatus : "restored")}";
                restored = true;
                continue;
            }
            if (visibility is not ISubagentTranscripts transcripts || tasks.ContainsKey(child.Id)) continue;
            IReadOnlyList<Agent.ContextTurn> turns;
            try { turns = await transcripts.ReadChildTurnsAsync(parent, child.Id, budget.Token); }
            catch (Exception e) when (e is RpcException or IOException or OperationCanceledException or InvalidOperationException or ArgumentException)
            { continue; }
            if (!Current()) return;
            if (!SubstantiveChildTranscript(turns) || tasks.Values.Any(t => t.Child == child.Id)) continue;
            var rows = NewTaskRows();
            foreach (var turn in turns)
                AppendChildTurn(rows, turn, parent, child.Id);
            var legacy = CreateTaskTab(parent, child.Id, child.Id, rows, hasTask: false);
            legacy.Status = "completed"; // CLI: non-task restored tabs are done.
            legacy.Restored = true;
            legacy.Label = $"Sub-agent {legacy.Number} · done";
            restored = true;
        }
        if (restored && Current()) RefreshTabs();
    }

    // Terminal parity (chat_tabs.go subAgentTabHasSubstantiveTranscript, without
    // counting the user prompt): tool activity, assistant text, or a failure.
    internal static bool SubstantiveChildTranscript(IReadOnlyList<Agent.ContextTurn> turns) => turns.Any(turn =>
        turn != null && (turn.Kind is "tool_use" or "tool_result" ||
        turn.Role == "assistant" && !string.IsNullOrWhiteSpace(turn.Body) ||
        turn.Role == "system" && (turn.Body.StartsWith("sub-agent failed:", StringComparison.Ordinal) ||
                                  turn.Body.Contains(" failed:", StringComparison.Ordinal))));

    internal static TranscriptRow? ChildTurnRow(Agent.ContextTurn turn, int index)
    {
        if (turn == null) return null;
        var id = $"child:{index}";
        if (turn.Kind is "tool_use" or "tool_result")
        {
            // The preview holds raw arguments or output, so it only says that there was something.
            if (turn.Kind == "tool_use" && turn.ToolName.Length != 0) return new(id, TranscriptKind.Tool, TaskTranscript.ToolName(turn.ToolName));
            return turn.Preview.Length == 0 ? null : new(id, TranscriptKind.Tool, turn.Kind == "tool_use" ? "Tool" : "Tool result");
        }
        if (string.IsNullOrWhiteSpace(turn.Body)) return null;
        return turn.Role switch
        {
            "user" => new(id, TranscriptKind.User, turn.Body),
            "assistant" => new(id, TranscriptKind.Assistant, turn.Body),
            "system" => HostEnvelope.Visible(turn.Body) is { } info ? new(id, TranscriptKind.Info, info) : null,
            _ => null
        };
    }
}
