using Grpc.Core;
using System.Text.Json;

namespace Cercano.Desktop;

public sealed partial class WorkspaceViewModel
{
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
    private readonly HashSet<string> pendingDetail = new(StringComparer.Ordinal);

    // Terminal parity for tool-call detail: expand a tool row to fetch the full
    // call (args, result, error flag), collapse back to the summary without refetching.
    internal void RequestToolDetail(TranscriptRow row, bool expand)
    {
        if (row.Kind != TranscriptKind.Tool || string.IsNullOrEmpty(row.ToolUseId)) return;
        var rows = Transcript;
        bool attached = ReferenceEquals(rows.Find(row.Id), row);
        if (!expand)
        {
            row.Expanded = false;
            row.ShowSummary();
            if (attached) rows.Refresh(row);
            return;
        }
        if (row.HasDetail)
        {
            row.Expanded = true;
            row.ShowDetail(ComposeDetail(row));
            if (attached) rows.Refresh(row);
            return;
        }
        var chat = Selected;
        if (Viewing || chat == null || !Owns(chat.Id) || agent is not IToolDetailSession detail)
        {
            Status = "Not sent. Tool detail needs your own chat.";
            if (attached) rows.Refresh(row);
            return;
        }
        row.Expanded = true;
        if (attached) rows.Refresh(row);
        // One in-flight fetch per row; a second expand waits for the same result.
        if (!pendingDetail.Add(row.Id)) return;
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        _ = FetchDetailAsync(row, rows, detail, chat.Id, row.ToolUseId, timeout);
    }

    private async Task FetchDetailAsync(TranscriptRow row, TranscriptRows rows, IToolDetailSession session,
        string chatId, string toolUseId, CancellationTokenSource timeout)
    {
        try
        {
            var detail = await session.ReadToolCallAsync(chatId, toolUseId, timeout.Token);
            bool IsCurrent() => ReferenceEquals(agent, session) && Selected?.Id == chatId &&
                ReferenceEquals(Transcript, rows) && ReferenceEquals(rows.Find(row.Id), row);
            if (!IsCurrent()) return;
            row.DetailArgs = detail == null ? null : PrettyArgs(detail.ArgsJson);
            row.DetailResult = detail?.Result;
            // An absent or in-flight detail snapshot cannot undo a streamed failure.
            row.DetailIsError |= detail?.IsError == true;
            row.HasDetail = true;
            if (row.Expanded) row.ShowDetail(ComposeDetail(row));
            rows.Refresh(row);
        }
        catch (OperationCanceledException)
        {
            // Silent: collapse or re-expansion decides what happens next.
        }
        catch (Exception error) when (error is RpcException or InvalidOperationException or IOException)
        {
            if (!ReferenceEquals(agent, session) || Selected?.Id != chatId ||
                !ReferenceEquals(Transcript, rows) || !ReferenceEquals(rows.Find(row.Id), row)) return;
            Status = "Tool detail is not available.";
            row.Expanded = false;
            row.ShowSummary();
            rows.Refresh(row);
        }
        finally
        {
            timeout.Dispose();
            pendingDetail.Remove(row.Id);
        }
    }

    /// <summary>Expands or collapses a folded run of tool calls. Members keep their own detail state.</summary>
    public void ToggleToolGroup(TranscriptRow row)
    {
        if (!row.IsToolGroup || row.ToolGroup is not { } group) return;
        group.Toggle(row);
    }

    private static string ComposeDetail(TranscriptRow row)
    {
        if (row.DetailArgs == null) return "(no details)";
        var result = row.DetailIsError ? $"Error: {row.DetailResult}" : row.DetailResult;
        return string.IsNullOrEmpty(result) ? row.DetailArgs : $"{row.DetailArgs}\n{result}";
    }

    private static string PrettyArgs(string argsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argsJson);
            return JsonSerializer.Serialize(document.RootElement, IndentedJson);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return argsJson;
        }
    }
}
