namespace Cercano.Desktop;

/// <summary>
/// Display projection over <see cref="TranscriptRows"/>: each contiguous run of two or more
/// Tool rows gets a synthesized summary row ("3 tool calls (2 Read, Edit)"). A collapsed run
/// shows only the summary; an expanded run shows the summary and then the original rows,
/// which keep their own per-call detail state. Any non-tool row (prose) splits a run.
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
    private bool dirty = true;
    private bool building;

    public TranscriptPresentation(TranscriptRows source) => this.source = source;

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
        var previous = groups;
        groups = new(StringComparer.Ordinal);
        for (int i = 0; i < source.Count; i++)
        {
            var row = source[i];
            int end = i;
            while (end < source.Count && source[end].Kind == TranscriptKind.Tool) end++;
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
            var expanded = run.Any(member => source.ExpandedToolGroups.Contains(member.Id));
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
                if (expanded) Add(member);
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

    /// <summary>True for a source row shown inside an expanded group (below its summary row).</summary>
    internal bool IsExpandedMember(TranscriptRow row)
    {
        Ensure();
        return !row.IsToolGroup && owners.TryGetValue(row, out var group) && group.Expanded;
    }

    /// <summary>The original rows folded under a summary row, in transcript order.</summary>
    internal IReadOnlyList<TranscriptRow> Members(TranscriptRow group)
    {
        Ensure();
        return members.TryGetValue(group, out var run) ? run : [];
    }

    internal void Toggle(TranscriptRow group)
    {
        Ensure();
        if (!members.TryGetValue(group, out var run)) return;
        if (group.Expanded)
            foreach (var member in run) source.ExpandedToolGroups.Remove(member.Id);
        else source.ExpandedToolGroups.Add(run[0].Id);
        dirty = true;
        Ensure(); // refreshes the summary row's Expanded state and notifies its view
        source.RaiseRegrouped();
    }

    // A streamed or refreshed member can change its tool name; keep the summary current.
    internal void SourceUpdated(TranscriptRow row)
    {
        if (dirty || row.IsToolGroup || !owners.TryGetValue(row, out var group)) return;
        var text = Summarize(members[group]);
        if (text == group.Text) return;
        group.SetGroupSummary(text);
        source.Refresh(group);
    }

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
