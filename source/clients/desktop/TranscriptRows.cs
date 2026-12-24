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
        if (streaming) buffer = new(text);
    }

    internal TranscriptRow(string id, TranscriptKind kind, string text, IReadOnlyList<SavedBlock>? blocks,
        Action<TranscriptRow, int> openImage) : this(id, kind, text)
    {
        Blocks = blocks;
        if (blocks != null) this.openImage = openImage;
    }

    public string Id { get; }
    public TranscriptKind Kind { get; }
    public string Text => snapshot ??= buffer!.ToString();
    public IReadOnlyList<SavedBlock>? Blocks { get; }

    // Tool detail. Null on rows without a tool_use id; toggled by the workspace view model.
    public string? ToolUseId { get; internal set; }
    public bool Expanded { get; internal set; }
    public string? DetailArgs { get; internal set; }
    public string? DetailResult { get; internal set; }
    public bool DetailIsError { get; internal set; }
    public bool HasDetail { get; internal set; }
    public Action<TranscriptRow, bool>? ToggleDetail { get; internal set; }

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
    public int Count => rows.Count;
    public TranscriptRow this[int index] => rows[index];
    public long TextUpdates { get; private set; }

    // The last explicit scroll target, including one not yet loaded. Null follows the tail.
    internal string DevWorkDir { get; set; } = "";
    internal (string Id, double Inset)? ScrollBookmark { get; set; }

    internal TranscriptRow? Find(string id) => byId.GetValueOrDefault(id);
    internal int IndexOf(string id) => byId.TryGetValue(id, out var row) ? rows.IndexOf(row) : -1;

    public void Append(TranscriptRow row)
    {
        byId.Add(row.Id, row);
        rows.Add(row);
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
        Inserted?.Invoke(page.Length);
    }

    public void AppendDelta(string id, string text, bool complete = false)
    {
        var row = byId[id];
        row.Update(text, complete);
        if (text.Length == 0) return;
        TextUpdates++;
        Updated?.Invoke(row);
    }

    public void Complete(string id) => AppendDelta(id, "", true);

    // Re-raise the update for a row mutated outside streaming, so realized views refresh.
    internal void Refresh(TranscriptRow row) => Updated?.Invoke(row);
}
