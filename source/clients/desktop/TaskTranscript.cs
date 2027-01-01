using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cercano.Desktop;

/// <summary>
/// Projects one task's durable progress records (SubscribeTasks: the server's
/// dispatchhistory.Recorder JSON, replayed verbatim) onto the task tab's rows the
/// way the main chat shows a turn, with terminal parity
/// (cli/internal/ui/task_subscription.go applyTaskSubscription and
/// applyTaskDispatchStartCard).
///
/// Redaction: only these fields are ever read — dispatch_start task, provider,
/// model, tier, is_cloud and granted_tools; model_response text blocks; tool_call and
/// tool_result tool_use_id, tool_name and is_error; note text. Tool arguments reach a row
/// only as an allowlisted one-line summary (ToolInvocation), work_dir only shortens its paths, and
/// tool output only sets whether a result exists. Reasoning, budgets and parent ids are never
/// copied. Exact arguments and output are read on demand from the child conversation
/// (ChildToolDetail.cs); child tool ids never drive a parent-chat lookup.
/// </summary>
internal sealed partial class TaskTranscript(TranscriptRows rows)
{
    internal const string KickoffId = "task";
    private const int MaxValue = 120;

    private readonly Dictionary<string, (TranscriptRow Row, int Epoch)> running = new(StringComparer.Ordinal);
    // Calls a terminal snapshot stopped; a result replayed after it still lands on its row.
    private readonly Dictionary<string, TranscriptRow> settled = new(StringComparer.Ordinal);
    // Saved assistant messages (restore hydration) already showing a replayed reply.
    private readonly HashSet<TranscriptRow> matched = new();
    // Every call id seen; a reused id is ambiguous in the saved transcript.
    private readonly Dictionary<string, TranscriptRow> calls = new(StringComparer.Ordinal);
    private string workDir = "";
    private string task = "";
    private Start? start;

    internal TranscriptRows Rows => rows;

    /// <summary>Makes a call row expandable against the child conversation; unset, rows stay plain.</summary>
    internal Action<TranscriptRow, string>? BindDetail { get; set; }

    private sealed record Start(string Route, string Provider, string Model, string Tier, IReadOnlyList<string> Tools);

    // Tool names are model-emitted strings: only plain identifiers are shown.
    [GeneratedRegex(@"\A[A-Za-z0-9_.:-]{1,64}\z")]
    private static partial Regex SafeName();

    internal static string ToolName(string? name) =>
        name is { } value && SafeName().IsMatch(value) && !ToolInvocation.LooksLikeKey(value) ? value : "Tool";

    /// <summary>The snapshot's assignment. Creates the single kickoff row only for an empty
    /// transcript (a restored tab already holding saved messages keeps them).</summary>
    internal void Assign(string assignment)
    {
        if (task.Length == 0 && assignment.Trim().Length != 0) task = assignment.Trim();
        if (rows.Find(KickoffId) is { } row) Replace(row);
        else if (rows.Count == 0 && task.Length != 0) rows.Append(new(KickoffId, TranscriptKind.Info, KickoffText()));
    }

    /// <summary>Applies one progress record. epoch is the live follow generation, or 0 while
    /// replaying: durations are recorded only for calls whose start and result were both
    /// observed live in the same follow (the record carries no timestamp).</summary>
    internal void Apply(Agent.TaskProgressRecord record, int epoch)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(record.PayloadJson);
            root = document.RootElement.Clone();
        }
        catch (JsonException) { return; }
        if (root.ValueKind != JsonValueKind.Object) return;
        switch (record.Kind)
        {
            case "dispatch_start":
                ApplyStart(root);
                break;
            case "model_response":
                if (root.TryGetProperty("blocks", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
                    foreach (var block in blocks.EnumerateArray())
                        if (String(block, "type") == "text" && String(block, "text") is { } text && text.Trim().Length != 0 &&
                            !SavedReply(text))
                            rows.Append(new($"progress:{record.Sequence}:{rows.Count}", TranscriptKind.Assistant, text));
                break;
            case "tool_call":
                BeginTool(record.Sequence, String(root, "tool_use_id"), String(root, "tool_name"), String(root, "args"), epoch);
                break;
            case "tool_result":
                CompleteTool(record.Sequence, String(root, "tool_use_id"), String(root, "tool_name"),
                    root.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True,
                    String(root, "content") is { Length: > 0 }, epoch);
                break;
            case "note":
                if (String(root, "text") is { } note && HostEnvelope.Visible(note) is { } visible && visible.Trim().Length != 0)
                    rows.Append(new($"progress:{record.Sequence}", TranscriptKind.Info, visible));
                break;
        }
        if (record.Kind is "tool_result" or "model_response" or "dispatch_done") RereadPartial();
    }

    // The child's transcript saves a result after its progress record: an open detail that was
    // read too early is read again when progress shows more may have been saved.
    private void RereadPartial()
    {
        foreach (var row in calls.Values)
            if (row is { Expanded: true, DetailPartial: true }) row.ToggleDetail?.Invoke(row, true);
    }

    private void Bind(TranscriptRow row, string? id)
    {
        if (BindDetail == null || id is not { Length: > 0 }) return;
        if (calls.TryAdd(id, row)) BindDetail(row, id);
        else WorkspaceViewModel.UnbindChildDetail(calls[id]);
    }

    /// <summary>A terminal task never answers its open calls: they stop running without an
    /// invented outcome or duration.</summary>
    internal void Settle()
    {
        foreach (var (id, (row, _)) in running)
        {
            row.Untimed = true;
            if (row.IsStreaming) rows.Complete(row.Id);
            settled[id] = row;
        }
        running.Clear();
        RereadPartial();
    }

    // A restored tab shows saved messages first; the durable replay of the same reply is not repeated.
    private bool SavedReply(string text)
    {
        for (int i = 0; i < rows.Count; i++)
            if (rows[i] is { Kind: TranscriptKind.Assistant } row && row.Id.StartsWith("saved:", StringComparison.Ordinal) &&
                row.Text.Trim() == text.Trim() && matched.Add(row))
                return true;
        return false;
    }

    private void ApplyStart(JsonElement root)
    {
        if (String(root, "work_dir") is { Length: > 0 } dir) workDir = dir;
        if (task.Length == 0 && String(root, "task") is { } assigned) task = assigned.Trim();
        var tools = new List<string>();
        if (root.TryGetProperty("granted_tools", out var granted) && granted.ValueKind == JsonValueKind.Array)
            foreach (var tool in granted.EnumerateArray())
                if (tool.ValueKind == JsonValueKind.String && tool.GetString() is { } name && ToolName(name) == name &&
                    !tools.Contains(name))
                    tools.Add(name);
        // is_cloud is authoritative in the persisted record (CLI: false means the local route).
        var cloud = root.TryGetProperty("is_cloud", out var isCloud) && isCloud.ValueKind == JsonValueKind.True;
        // A redelivered record only fills what an earlier one left empty.
        start = start == null
            ? new(cloud ? "cloud" : "open", Value(root, "provider"), Value(root, "model"), Value(root, "tier"), tools)
            : start with
            {
                Provider = start.Provider.Length != 0 ? start.Provider : Value(root, "provider"),
                Model = start.Model.Length != 0 ? start.Model : Value(root, "model"),
                Tier = start.Tier.Length != 0 ? start.Tier : Value(root, "tier"),
                Tools = start.Tools.Count != 0 ? start.Tools : tools
            };
        if (rows.Find(KickoffId) is { } row) Replace(row);
        else if (rows.Count == 0) rows.Append(new(KickoffId, TranscriptKind.Info, KickoffText()));
        else rows.Prepend([new TranscriptRow(KickoffId, TranscriptKind.Info, KickoffText())]); // keep it on top
    }

    private void Replace(TranscriptRow row)
    {
        var text = KickoffText();
        if (row.Text == text) return;
        row.Replace(text);
        rows.Refresh(row);
    }

    private void BeginTool(long sequence, string? id, string? name, string? args, int epoch)
    {
        if (id is { Length: > 0 } && (running.ContainsKey(id) || settled.ContainsKey(id))) return;
        var row = new TranscriptRow($"progress:{sequence}", TranscriptKind.Tool, ToolName(name), streaming: true)
        {
            Untimed = epoch == 0
        };
        ToolInvocation.Apply(row, ToolName(name), args, workDir);
        Bind(row, id);
        rows.Append(row);
        if (id is { Length: > 0 }) running[id] = (row, epoch);
        else rows.Complete(row.Id); // uncorrelatable: never stays running forever
    }

    private void CompleteTool(long sequence, string? id, string? name, bool error, bool output, int epoch)
    {
        if (id is { Length: > 0 } && running.Remove(id, out var call))
        {
            call.Row.DetailIsError = error;
            call.Row.ResultSeen = output;
            if (epoch == 0 || call.Epoch != epoch) call.Row.Untimed = true;
            if (call.Row.IsStreaming) rows.Complete(call.Row.Id);
            else rows.Refresh(call.Row);
            return;
        }
        if (id is { Length: > 0 } && settled.Remove(id, out var stopped))
        {
            stopped.DetailIsError = error;
            stopped.ResultSeen = output;
            rows.Refresh(stopped);
            return;
        }
        // A result whose call is not in this transcript still shows its outcome.
        var row = new TranscriptRow($"progress:{sequence}", TranscriptKind.Tool, ToolName(name))
        {
            DetailIsError = error, ResultSeen = output
        };
        Bind(row, id);
        rows.Append(row);
    }

    private string KickoffText()
    {
        var text = new StringBuilder("Sub-agent started");
        if (start != null)
        {
            text.Append('\n');
            var route = start.Provider.Length == 0 ? start.Route : $"{start.Route} / {start.Provider}";
            text.Append($"\n- Route: `{route}`");
            if (start.Model.Length != 0) text.Append($"\n- Model: `{start.Model}`");
            if (start.Tier.Length != 0) text.Append($"\n- Tier: `{start.Tier}`");
            if (start.Tools.Count != 0) text.Append("\n- Tools: ").AppendJoin(", ", start.Tools.Select(t => $"`{t}`"));
        }
        text.Append("\n\n");
        if (task.Length == 0) text.Append("Waiting for the delegated task…");
        else text.AppendJoin('\n', task.Replace("\r\n", "\n").Split('\n').Select(line => "> " + line));
        return text.ToString();
    }

    private static string? String(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // One short display line; backticks are dropped so values stay inside their code span.
    private static string Value(JsonElement root, string name)
    {
        var value = String(root, name);
        if (value == null) return "";
        var line = new string(value.Where(c => !char.IsControl(c) && c != '`').ToArray()).Trim();
        return line.Length > MaxValue ? line[..(MaxValue - 1)] + "…" : line;
    }
}
