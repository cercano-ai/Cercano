using System.ComponentModel;
using System.Text;

namespace Cercano.Desktop;

public enum TranscriptKind { User, Assistant, Tool, Code, Info, Warning, Error, Attachment, Recap }

public sealed class TranscriptRow : INotifyPropertyChanged
{
    private StringBuilder? buffer;
    private string? snapshot;
    private string? summary;
    private readonly Action<TranscriptRow, int>? openImage;

    public TranscriptRow(string id, TranscriptKind kind, string text, bool streaming = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(text);
        Id = id;
        Kind = kind;
        snapshot = text;
        if (streaming)
        {
            buffer = new(text);
            started = System.Diagnostics.Stopwatch.GetTimestamp();
        }
    }

    private readonly long started;

    // Client-observed run time of a live tool call (start event to completion); null when unknown.
    internal TimeSpan? Duration { get; set; }

    // Completion was not observed live (replayed or settled task progress): record no duration.
    internal bool Untimed { get; set; }

    internal TranscriptRow(string id, TranscriptKind kind, string text, IReadOnlyList<SavedBlock>? blocks,
        Action<TranscriptRow, int> openImage) : this(id, kind, text)
    {
        Blocks = blocks;
        if (blocks != null) this.openImage = openImage;
    }

    public string Id { get; }
    public TranscriptKind Kind { get; }
    internal string? Heading { get; init; } // replaces the kind's label on Error-styled rows that are not errors
    internal PauseAlert? Alert { get; set; } // a paused run's block that also shows its question
    internal TranscriptRow? ShownIn { get; set; } // the block that shows this row's content instead
    public string Text => snapshot ??= buffer!.ToString();
    public IReadOnlyList<SavedBlock>? Blocks { get; }

    // Tool detail. Null on rows without a tool_use id; toggled by the workspace view model.
    public string? ToolUseId { get; internal set; }
    public bool Expanded { get; internal set; }
    internal string? DetailToolName { get; set; }
    public string? DetailArgs { get; internal set; }
    public string? DetailResult { get; internal set; }
    public bool DetailIsError { get; internal set; }
    internal bool ApprovalCall { get; set; }
    internal bool HiddenPendingApproval => ApprovalCall && IsStreaming;
    public bool HasDetail { get; internal set; }

    // Sub-agent calls: argument summary, the conversation that holds the call, whether a
    // non-empty result was recorded (null: none seen), and what a detail read is still missing.
    internal string? Invocation { get; set; }
    internal string? Activity { get; set; } // what a folded group member did, instead of its command
    internal string? ActivityGroup { get; set; } // what a whole group of such calls did
    internal string? ChildConversation { get; set; }
    internal bool? ResultSeen { get; set; }
    internal string? DetailNote { get; set; }
    internal bool DetailPartial { get; set; }
    public Action<TranscriptRow, bool>? ToggleDetail { get; internal set; }

    // Saved images a tool call returned (matched by tool_use_id within the chat), shown
    // only inside the call's expanded detail. Preview indexes are ToolImageBase - i.
    internal const int ToolImageBase = -3;
    private Action<TranscriptRow, int>? openToolImage;
    public IReadOnlyList<SavedBlock>? ToolImages { get; private set; }

    internal void SetToolImages(IReadOnlyList<SavedBlock> images, Action<TranscriptRow, int> open)
    {
        ToolImages = images;
        openToolImage = open;
    }

    internal void ClearToolImages()
    {
        ToolImages = null;
        openToolImage = null;
    }

    public void OpenToolImage(int index) => openToolImage?.Invoke(this, ToolImageBase - index);

    // Presentation-only summary row for a contiguous run of tool rows. Text holds the
    // summary ("3 tool calls (2 Read, Edit)") and Expanded the group's fold state.
    public bool IsToolGroup { get; internal init; }
    internal TranscriptPresentation? ToolGroup { get; init; }
    internal TranscriptRow? GroupFirst { get; set; }

    // A finished row whose content is rebuilt in place (the task kickoff card).
    internal void Replace(string text)
    {
        if (buffer != null) throw new InvalidOperationException("Streaming transcript row");
        summary = null;
        snapshot = text;
        PropertyChanged?.Invoke(this, new(nameof(Text)));
    }

    internal void SetGroupSummary(string text)
    {
        snapshot = text;
        PropertyChanged?.Invoke(this, new(nameof(Text)));
    }

    // The collapsed one-line text, even while per-call detail is showing.
    internal string SummaryText => summary ?? Text;

    public void OpenImage(int blockIndex) => openImage?.Invoke(this, blockIndex);

    internal void ShowDetail(string text)
    {
        summary ??= Text;
        snapshot = text;
        PropertyChanged?.Invoke(this, new(nameof(Text)));
    }

    internal void ShowSummary()
    {
        if (summary == null) return;
        snapshot = summary;
        PropertyChanged?.Invoke(this, new(nameof(Text)));
    }

    public bool IsStreaming => buffer != null;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(string delta, bool complete)
    {
        if (buffer == null) throw new InvalidOperationException("Completed transcript row");
        if (delta.Length != 0)
        {
            buffer.Append(delta);
            snapshot = null;
        }
        if (complete)
        {
            snapshot = Text;
            buffer = null;
            if (Kind == TranscriptKind.Tool && started != 0 && !Untimed)
                Duration ??= System.Diagnostics.Stopwatch.GetElapsedTime(started);
        }
        if (delta.Length != 0) PropertyChanged?.Invoke(this, new(nameof(Text)));
        if (complete) PropertyChanged?.Invoke(this, new(nameof(IsStreaming)));
    }
}

/// <summary>UI-thread history. Submit one accumulated text delta per active block per dispatcher batch.</summary>
public sealed class TranscriptRows
{
    private readonly List<TranscriptRow> rows = new();
    private readonly Dictionary<string, TranscriptRow> byId = new();
    internal event Action<int>? Inserted; // number inserted before existing rows; zero for append
    internal event Action<TranscriptRow>? Updated;
    internal event Action? Regrouped; // a tool group expanded or collapsed
    private TranscriptPresentation? display;
    public int Count => rows.Count;
    public TranscriptRow this[int index] => rows[index];
    public long TextUpdates { get; private set; }

    // The last explicit scroll target, including one not yet loaded. Null follows the tail.
    internal string DevWorkDir { get; set; } = "";

    // False for task transcripts: their tool groups never open in the selected chat's preview.
    internal bool Previewable { get; init; } = true;
    internal (string Id, double Inset)? ScrollBookmark { get; set; }

    // Expanded tool groups, keyed by member row ids so the state survives regrouping,
    // appended calls, prepended history pages and new views over these rows.
    internal HashSet<string> ExpandedToolGroups { get; init; } = new(StringComparer.Ordinal);

    // Groups the user folded while a call was still running (running groups open by default).
    internal HashSet<string> CollapsedToolGroups { get; init; } = new(StringComparer.Ordinal);

    /// <summary>The original rows folded under a tool-group summary row, even while collapsed.
    /// Empty for rows that are not a summary of this transcript.</summary>
    internal IReadOnlyList<TranscriptRow> ToolGroupMembers(TranscriptRow summary) =>
        summary is { IsToolGroup: true } && ReferenceEquals(summary.ToolGroup, display) && display != null
            ? display.Members(summary) : [];

    /// <summary>What the transcript view shows: these rows with contiguous tool rows folded.</summary>
    internal TranscriptPresentation Display => display ??= new(this);
    internal void RaiseRegrouped() => Regrouped?.Invoke();

    // The open main-chat turn shown as the trailing working line; null when idle.
    // Owned per transcript, so chat switches and task panes never see another turn's line.
    private TurnActivity? activity;
    internal TurnActivity? Activity
    {
        get => activity;
        set
        {
            if (ReferenceEquals(activity, value)) return;
            activity = value;
            ActivityChanged?.Invoke();
        }
    }
    internal event Action? ActivityChanged;

    internal TranscriptRow? Find(string id) => byId.GetValueOrDefault(id);
    internal int IndexOf(string id) => byId.TryGetValue(id, out var row) ? rows.IndexOf(row) : -1;

    public void Append(TranscriptRow row)
    {
        byId.Add(row.Id, row);
        rows.Add(row);
        display?.Invalidate();
        Inserted?.Invoke(0);
    }

    public void Prepend(IEnumerable<TranscriptRow> history)
    {
        var page = history.ToArray();
        if (page.Length == 0) return;
        var ids = new HashSet<string>();
        foreach (var row in page)
            if (byId.ContainsKey(row.Id) || !ids.Add(row.Id))
                throw new ArgumentException("Duplicate transcript id", nameof(history));
        foreach (var row in page) byId.Add(row.Id, row);
        rows.InsertRange(0, page);
        display?.Invalidate();
        Inserted?.Invoke(page.Length);
    }

    public void AppendDelta(string id, string text, bool complete = false)
    {
        var row = byId[id];
        var wasStreaming = row.IsStreaming;
        row.Update(text, complete);
        if (complete && wasStreaming && row.ApprovalCall) InvalidateDisplay();
        if (text.Length == 0)
        {
            // A tool call finishing without new text still changes its line (running → done)
            // and may fold its group.
            if (complete && wasStreaming && row.Kind == TranscriptKind.Tool)
            {
                Updated?.Invoke(row);
                display?.SourceUpdated(row);
            }
            return;
        }
        TextUpdates++;
        Updated?.Invoke(row);
        display?.SourceUpdated(row);
    }

    internal void MarkApprovalCall(TranscriptRow row)
    {
        row.ApprovalCall = true;
        InvalidateDisplay();
    }

    // Folds a row's content into another block, or gives it its own place again.
    internal void ShowIn(TranscriptRow row, TranscriptRow? block)
    {
        if (ReferenceEquals(row.ShownIn, block)) return;
        row.ShownIn = block;
        InvalidateDisplay();
    }

    private void InvalidateDisplay()
    {
        display?.Invalidate();
        RaiseRegrouped();
    }

    public void Complete(string id) => AppendDelta(id, "", true);

    // Re-raise the update for a row mutated outside streaming, so realized views refresh.
    internal void Refresh(TranscriptRow row)
    {
        Updated?.Invoke(row);
        display?.SourceUpdated(row);
    }
}
