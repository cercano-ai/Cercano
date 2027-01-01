namespace Cercano.Desktop;

/// <summary>
/// Display projection over <see cref="TranscriptRows"/>: each contiguous run of two or more
/// Tool rows gets a synthesized summary row ("3 tool calls (2 Read, Edit)"). A collapsed run
/// keeps failed calls visible below the summary, along with running calls unless explicitly folded.
/// An expanded run shows all original rows with their per-call detail state. Any non-tool row splits a run.
/// The source rows are never modified, reordered or removed.
/// </summary>
internal sealed class TranscriptPresentation
{
    internal const string GroupIdPrefix = "toolgroup:";

    private readonly TranscriptRows source;
    private readonly List<TranscriptRow> visible = new();
    private readonly Dictionary<TranscriptRow, int> positions = new();
    private readonly Dictionary<TranscriptRow, TranscriptRow> owners = new(); // member -> summary row
    private readonly Dictionary<TranscriptRow, TranscriptRow[]> members = new(); // summary row -> run
    private Dictionary<string, TranscriptRow> groups = new(StringComparer.Ordinal); // first member id -> summary row
    private readonly HashSet<TranscriptRow> continuations = new(); // assistant rows that continue a turn
    private bool dirty = true;
    private bool building;

    public TranscriptPresentation(TranscriptRows source) => this.source = source;

    /// False for task transcripts: the preview pane only examines the selected chat's own rows.
    internal bool Previewable => source.Previewable;

    public int Count { get { Ensure(); return visible.Count; } }
    public TranscriptRow this[int index] { get { Ensure(); return visible[index]; } }

    internal void Invalidate() => dirty = true;

    internal void Ensure()
    {
        if (!dirty || building) return;
        building = true;
        var changed = new List<TranscriptRow>();
        try
        {
            Rebuild(changed);
            dirty = false;
        }
        finally { building = false; }
        // Notify after the projection is consistent, so listeners can read it.
        foreach (var row in changed) source.Refresh(row);
    }

    private void Rebuild(List<TranscriptRow> changed)
    {
        visible.Clear();
        positions.Clear();
        owners.Clear();
        members.Clear();
        continuations.Clear();
        var previous = groups;
        groups = new(StringComparer.Ordinal);
        var replied = false; // an assistant row has already headed the current turn
        for (int i = 0; i < source.Count; i++)
        {
            var row = source[i];
            if (row.HiddenPendingApproval || row.ShownIn != null) continue;
            // Later assistant rows of the same turn (after tools, notices or errors) get no new header.
            if (row.Kind is TranscriptKind.User or TranscriptKind.Recap) replied = false;
            else if (row.Kind == TranscriptKind.Assistant)
            {
                if (replied) continuations.Add(row);
                replied = true;
            }
            int end = i;
            while (end < source.Count && source[end].Kind == TranscriptKind.Tool && !source[end].HiddenPendingApproval) end++;
            if (end - i < 2)
            {
                Add(row);
                continue;
            }
            var run = new TranscriptRow[end - i];
            for (int k = 0; k < run.Length; k++) run[k] = source[i + k];
            var key = run[0].Id;
            if (!previous.TryGetValue(key, out var group))
                group = new TranscriptRow(GroupIdPrefix + key, TranscriptKind.Tool, "") { IsToolGroup = true, ToolGroup = this };
            group.GroupFirst = run[0];
            var expanded = IsOpen(run);
            var text = Summarize(run);
            if (group.Expanded != expanded || group.Text != text)
            {
                group.Expanded = expanded;
                group.SetGroupSummary(text);
                changed.Add(group);
            }
            groups[key] = group;
            members[group] = run;
            Add(group);
            foreach (var member in run)
            {
                owners[member] = group;
                if (IsShown(run, member, expanded)) Add(member);
            }
            i = end - 1;
        }
    }

    private void Add(TranscriptRow row)
    {
        positions[row] = visible.Count;
        visible.Add(row);
    }

    /// <summary>Display index of a source or summary row; a hidden member maps to its summary.</summary>
    internal int IndexFor(TranscriptRow? row)
    {
        Ensure();
        if (row == null) return -1;
        if (row.ShownIn is { } block) return IndexFor(block);
        if (positions.TryGetValue(row, out var index)) return index;
        if (owners.TryGetValue(row, out var group) && positions.TryGetValue(group, out index)) return index;
        // A summary row whose run changed shape: fall back to where its first call is now.
        return row.IsToolGroup && row.GroupFirst is { } first && !first.IsToolGroup ? IndexFor(first) : -1;
    }

    internal int IndexOfId(string id)
    {
        if (id.StartsWith(GroupIdPrefix, StringComparison.Ordinal))
        {
            var first = source.Find(id[GroupIdPrefix.Length..]);
            Ensure();
            if (first != null && owners.TryGetValue(first, out var group)) return positions[group];
            return IndexFor(first);
        }
        return source.Find(id) is { } row ? IndexFor(row) : -1;
    }

    /// <summary>True for a source row shown inside a group (below its summary row): every call of an
    /// expanded group, or a still-running call of a group in its default state.</summary>
    internal bool IsExpandedMember(TranscriptRow row)
    {
        Ensure();
        return !row.IsToolGroup && owners.ContainsKey(row) && positions.ContainsKey(row);
    }

    /// <summary>The original rows folded under a summary row, in transcript order.</summary>
    internal IReadOnlyList<TranscriptRow> Members(TranscriptRow group)
    {
        Ensure();
        return members.TryGetValue(group, out var run) ? run : [];
    }

    /// <summary>True for an assistant row continuing a turn that already showed the assistant header.</summary>
    internal bool IsContinuation(TranscriptRow row)
    {
        Ensure();
        return continuations.Contains(row);
    }

    // Fully open only when the user opened it. By default a run shows its summary plus just the
    // calls still running (in order), so each call folds into the summary as it finishes.
    private bool IsOpen(TranscriptRow[] run) => run.Any(member => source.ExpandedToolGroups.Contains(member.Id));

    // The user folded this run while a call was running: hide running rows, not failures.
    private bool IsFolded(TranscriptRow[] run) => run.Any(member => source.CollapsedToolGroups.Contains(member.Id));

    // Call IDs correlate outcomes to calls, not retries to failed calls. Never fold
    // away a failure based on the outcomes of other members of the run.
    private bool IsShown(TranscriptRow[] run, TranscriptRow member, bool expanded) =>
        expanded || member.DetailIsError || (member.IsStreaming && !IsFolded(run));

    // True when the shown members no longer match the fold state (a call started or finished).
    private bool ShapeChanged(TranscriptRow[] run, TranscriptRow group)
    {
        var expanded = IsOpen(run);
        if (expanded != group.Expanded) return true;
        foreach (var member in run)
            if (IsShown(run, member, expanded) != positions.ContainsKey(member)) return true;
        return false;
    }

    internal void Toggle(TranscriptRow group)
    {
        Ensure();
        if (!members.TryGetValue(group, out var run)) return;
        foreach (var member in run)
        {
            source.ExpandedToolGroups.Remove(member.Id);
            source.CollapsedToolGroups.Remove(member.Id);
        }
        if (!group.Expanded) source.ExpandedToolGroups.Add(run[0].Id);
        else if (run.Any(member => member.IsStreaming)) source.CollapsedToolGroups.Add(run[0].Id);
        dirty = true;
        Ensure(); // refreshes the summary row's Expanded state and notifies its view
        source.RaiseRegrouped();
    }

    // A streamed or refreshed member can change its tool name or status; keep the summary
    // current, and fold the run in place once its last running call finishes.
    internal void SourceUpdated(TranscriptRow row)
    {
        if (dirty || building || row.IsToolGroup || !owners.TryGetValue(row, out var group)) return;
        var run = members[group];
        if (ShapeChanged(run, group))
        {
            dirty = true;
            Ensure();
            source.RaiseRegrouped();
            // The fold changed, and so may the summary's status (running → done/failed).
            if (owners.TryGetValue(row, out var current)) source.Refresh(current);
            return;
        }
        var text = Summarize(run);
        if (text != group.Text) group.SetGroupSummary(text);
        source.Refresh(group); // status (running, failures, duration) may have changed
    }

    /// <summary>Compact one-line action text for a tool row; never raw JSON. A folded member of a
    /// group says what it did; a call on its own, or an expanded one, keeps its command.</summary>
    internal static string Describe(TranscriptRow row, bool member)
        => member && !row.Expanded && row.Activity is { } activity ? $"{Humanize(row.SummaryText)} · {activity}" : Describe(row);

    internal static string Describe(TranscriptRow row)
    {
        if (row.IsToolGroup) return row.Text;
        if (row.Invocation is { } invocation)
        {
            var call = $"{Humanize(row.SummaryText)} · {invocation}";
            return call.Length > 200 ? call[..199] + "…" : call;
        }
        var text = row.SummaryText.Trim();
        if (text.Length == 0) return "Tool";
        if (text[0] is '{' or '[') return DescribeJson(text);
        var newline = text.IndexOfAny(['\r', '\n']);
        if (newline >= 0) text = text[..newline].TrimEnd() + " …";
        var colon = text.IndexOf(':');
        string name = text, rest = "";
        if (colon > 0 && text[..colon].All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.'))
            (name, rest) = (text[..colon], text[(colon + 1)..].Trim());
        else if (text.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.')) name = text; // bare tool name
        else return text.Length > 200 ? text[..199] + "…" : text; // already prose: keep verbatim
        if (rest.Length != 0 && rest[0] is '{' or '[') rest = DescribeJson(rest, nameless: true);
        var label = Humanize(name);
        var line = rest.Length == 0 ? label : $"{label} · {rest}";
        return line.Length > 200 ? line[..199] + "…" : line;
    }

    // "task_wait" -> "Task wait"; "mcp__fs__read" -> "Read".
    private static string Humanize(string name)
    {
        var at = name.LastIndexOf("__", StringComparison.Ordinal);
        if (at >= 0 && at + 2 < name.Length) name = name[(at + 2)..];
        name = name.Replace('_', ' ').Trim();
        if (name.Length == 0) return "Tool";
        return char.IsLower(name[0]) ? char.ToUpperInvariant(name[0]) + name[1..] : name;
    }

    private static readonly string[] SalientKeys =
        ["path", "file_path", "file", "command", "cmd", "pattern", "query", "url", "name", "description", "summary"];

    private static string DescribeJson(string text, bool nameless = false)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.Array)
                return $"{root.GetArrayLength()} item{(root.GetArrayLength() == 1 ? "" : "s")}";
            if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
                foreach (var key in SalientKeys)
                    if (root.TryGetProperty(key, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String &&
                        value.GetString() is { Length: > 0 } salient)
                    {
                        var first = salient.Split('\n', 2)[0];
                        return nameless ? first : $"Tool · {first}";
                    }
        }
        catch (System.Text.Json.JsonException) { }
        // Nameless: no salient arg means no suffix; the caret already offers the full detail.
        return nameless ? "" : "Tool result";
    }

    /// <summary>Muted trailing status: running, failure and duration where known; empty otherwise.</summary>
    internal static string Status(TranscriptRow row)
    {
        if (row.IsToolGroup && row.ToolGroup is { } presentation)
        {
            var run = presentation.Members(row);
            var running = run.Count(member => member.IsStreaming);
            var failed = run.Count(member => member.DetailIsError);
            var parts = new List<string>();
            if (running != 0) parts.Add(running == run.Count ? "running…" : $"{running} running…");
            if (failed != 0) parts.Add($"{failed} failed");
            if (running == 0 && run.Count != 0 && run.All(member => member.Duration != null))
                parts.Add(FormatDuration(TimeSpan.FromTicks(run.Sum(member => member.Duration!.Value.Ticks))));
            return string.Join(" · ", parts);
        }
        if (row.IsStreaming) return "running…";
        var duration = row.Duration is { } elapsed ? FormatDuration(elapsed) : null;
        if (row.DetailIsError) return duration == null ? "failed" : $"failed · {duration}";
        return duration ?? "";
    }

    internal static string FormatDuration(TimeSpan span) => span.TotalSeconds switch
    {
        < 1 => $"{Math.Max(0, (int)span.TotalMilliseconds)}ms",
        < 10 => $"{span.TotalSeconds:0.0}s",
        < 60 => $"{(int)span.TotalSeconds}s",
        _ => $"{(int)span.TotalMinutes}m {span.Seconds:00}s"
    };

    internal static string Summarize(IReadOnlyList<TranscriptRow> run)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var row in run)
        {
            var name = ToolName(row.SummaryText);
            if (counts.TryGetValue(name, out var count)) counts[name] = count + 1;
            else
            {
                counts[name] = 1;
                order.Add(name);
            }
        }
        var parts = order.Select(name => counts[name] > 1 ? $"{counts[name]} {name}" : name);
        var label = run.Count == 1 ? "1 tool call" : $"{run.Count} tool calls";
        // One shared, recognised activity reads as what the run did; anything mixed keeps the counts.
        if (run.Count != 0 && run[0].ActivityGroup is { } activity && run.All(row => row.ActivityGroup == activity))
            return $"{label} · {activity}";
        return $"{label} ({string.Join(", ", parts)})";
    }

    // "read: 3 lines" -> "Read"; "Edit main.go" -> "Edit".
    internal static string ToolName(string text)
    {
        var trimmed = text.TrimStart();
        var end = trimmed.IndexOfAny([':', ' ', '\t', '\r', '\n', '(']);
        var name = end < 0 ? trimmed : trimmed[..end];
        if (name.Length == 0) return "Tool";
        return char.IsLower(name[0]) ? char.ToUpperInvariant(name[0]) + name[1..] : name;
    }
}
