using Grpc.Core;

namespace Cercano.Desktop;

/// <summary>Exact arguments and recorded result of one call in a sub-agent's own conversation.</summary>
public interface IChildToolDetails
{
    Task<ToolCallDetail?> ReadChildToolCallAsync(string parent, string child, string toolUseId, CancellationToken token);
}

public sealed partial class AgentSession : IChildToolDetails
{
    public async Task<ToolCallDetail?> ReadChildToolCallAsync(string parent, string child, string toolUseId, CancellationToken token)
    {
        // Same refusals as ReadChildTurnsAsync: the owner of the parent chat reads its children.
        if (viewer || pin != null && pin.Conversation != parent) throw new InvalidOperationException();
        ArgumentException.ThrowIfNullOrWhiteSpace(parent);
        ArgumentException.ThrowIfNullOrWhiteSpace(child);
        ArgumentException.ThrowIfNullOrWhiteSpace(toolUseId);
        if (child == parent) throw new InvalidOperationException();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        try
        {
            var response = await client.GetToolCallAsync(new() { ConversationId = child, ToolUseId = toolUseId },
                deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: linked.Token).ResponseAsync.ConfigureAwait(false);
            return response.Found
                ? new(response.ToolName, response.ArgsJson, response.Result, response.IsError, response.StartLine) : null;
        }
        catch (RpcException) when (linked.IsCancellationRequested) { throw new OperationCanceledException(linked.Token); }
    }
}

public sealed partial class WorkspaceViewModel
{
    // Row ids repeat between task tabs, so in-flight child reads are tracked by row.
    private readonly HashSet<TranscriptRow> pendingChildDetail = new();

    /// <summary>Expands or collapses a call in a sub-agent transcript. Looks up only the child
    /// conversation, never the selected parent chat. A detail read before its result was saved
    /// stays open to another read; a settled one is cached.</summary>
    internal void RequestChildToolDetail(string parent, string child, TranscriptRows rows, TranscriptRow row, bool expand)
    {
        if (row.Kind != TranscriptKind.Tool) return;
        if (!expand)
        {
            row.Expanded = false;
            row.ShowSummary();
            rows.Refresh(row);
            return;
        }
        // Checked before cached detail too: ownership can end after a read.
        if (Viewing || selected?.Id != parent || !Owns(parent) || agent is not IChildToolDetails session)
        {
            Status = "Not sent. Tool detail needs your own chat.";
            ForgetChildDetail(rows, row);
            return;
        }
        if (row.HasDetail)
        {
            row.Expanded = true;
            row.ShowDetail(ComposeDetail(row));
            rows.Refresh(row);
            if (!row.DetailPartial) return;
        }
        if (row.ToolUseId is not { Length: > 0 } id) return;
        row.Expanded = true;
        rows.Refresh(row);
        if (pendingChildDetail.Add(row)) _ = FetchChildDetailAsync(session, parent, child, id, rows, row);
    }

    private async Task FetchChildDetailAsync(IChildToolDetails session, string parent, string child, string id,
        TranscriptRows rows, TranscriptRow row)
    {
        bool Current() => !lifetime.IsCancellationRequested && ReferenceEquals(agent, session) && selected?.Id == parent &&
            Owns(parent) && row.ToolUseId == id && ReferenceEquals(rows.Find(row.Id), row) &&
            tasks.Values.Any(tab => tab.Child == child && ReferenceEquals(tab.Rows, rows));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var detail = await session.ReadChildToolCallAsync(parent, child, id, timeout.Token);
            if (!Current())
            {
                if (!Owns(parent)) ForgetChildDetail(rows, row);
                return;
            }
            row.DetailToolName = detail?.ToolName;
            row.DetailArgs = detail?.ArgsJson;
            row.DetailResult = detail?.Result;
            row.DetailIsError |= detail?.IsError == true;
            (row.DetailNote, row.DetailPartial) = detail switch
            {
                null => (null, true), // "(no details)": not in the child's saved transcript
                { Result.Length: > 0 } => (null, false),
                _ when row.IsStreaming => ("(still running, no result yet)", true),
                _ when row.ResultSeen == true => ("(result not in the saved transcript yet)", true),
                _ when row.ResultSeen == false => ("(empty result)", false),
                _ => ("(no result recorded)", true)
            };
            row.HasDetail = true;
            if (row.Expanded) row.ShowDetail(ComposeDetail(row));
            rows.Refresh(row);
        }
        catch (Exception error) when (error is RpcException or InvalidOperationException or IOException or OperationCanceledException)
        {
            if (!Current())
            {
                if (!Owns(parent)) ForgetChildDetail(rows, row);
                return;
            }
            Status = "Tool detail is not available.";
            if (error is RpcException { StatusCode: StatusCode.PermissionDenied })
            {
                // The host can refuse this owner before the attachment reports the loss.
                ForgetChildDetails();
                return;
            }
            if (row.HasDetail) return; // an earlier partial read stays readable
            row.Expanded = false;
            row.ShowSummary();
            rows.Refresh(row);
        }
        finally { pendingChildDetail.Remove(row); }
    }

    /// <summary>Closes and drops every exact detail in the open sub-agent tabs once the chat is no
    /// longer owned here. Summaries, statuses and the calls themselves stay.</summary>
    private void ForgetUnownedChildDetails()
    {
        if (selected != null && !Owns(selected.Id)) ForgetChildDetails();
    }

    private void ForgetChildDetails()
    {
        foreach (var tab in tasks.Values)
            for (int i = 0; i < tab.Rows.Count; i++)
                if (tab.Rows[i] is { Kind: TranscriptKind.Tool } row && (row.HasDetail || row.Expanded))
                    ForgetChildDetail(tab.Rows, row);
    }

    private static void ForgetChildDetail(TranscriptRows rows, TranscriptRow row)
    {
        row.Expanded = false;
        row.HasDetail = row.DetailPartial = false;
        row.DetailToolName = row.DetailArgs = row.DetailResult = row.DetailNote = null;
        row.ShowSummary();
        rows.Refresh(row);
    }

    private void BindChildDetail(TranscriptRow row, string parent, string child, TranscriptRows rows, string id)
    {
        row.ToolUseId = id;
        row.ChildConversation = child;
        row.ToggleDetail = (target, expand) => RequestChildToolDetail(parent, child, rows, target, expand);
    }

    // The id was used by another call too: a lookup could return that one. A detail already read stays.
    internal static void UnbindChildDetail(TranscriptRow row)
    {
        if (row.HasDetail) row.DetailPartial = false;
        else (row.ToolUseId, row.Expanded) = (null, false);
    }

    // A restored non-task child's stored turn. A result belongs to its call's row, which reads it
    // on demand. Stored turns carry only their first call's identity; anything else is disclosed.
    private void AppendChildTurn(TranscriptRows rows, Agent.ContextTurn turn, string parent, string child)
    {
        if (turn == null) return;
        if (turn.ToolUseRef.Length != 0)
            for (int i = rows.Count - 1; i >= 0; i--)
                if (rows[i].ToolUseId == turn.ToolUseRef)
                {
                    rows[i].ResultSeen = turn.Body.Length != 0;
                    return;
                }
        if (ChildTurnRow(turn, rows.Count) is not { } row) return;
        if (turn.Kind == "tool_use" && turn.ToolUseId.Length != 0)
        {
            ToolInvocation.Apply(row, TaskTranscript.ToolName(turn.ToolName), turn.ToolArgs);
            var reused = Enumerable.Range(0, rows.Count).Select(i => rows[i]).FirstOrDefault(r => r.ToolUseId == turn.ToolUseId);
            if (reused == null) BindChildDetail(row, parent, child, rows, turn.ToolUseId);
            else UnbindChildDetail(reused);
        }
        rows.Append(row);
        if (row.ChildConversation != null && !$"{turn.ToolName} {turn.ToolArgs}".StartsWith(turn.Body, StringComparison.Ordinal))
            rows.Append(new($"child:{rows.Count}", TranscriptKind.Info, "This saved turn has other text or tool calls that are not shown."));
    }
}
