using System.ComponentModel;
using Grpc.Core;

namespace Cercano.Desktop;

/// One call of an examined tool group, as listed in the preview pane. Details and raw
/// output are fetched and revealed here only; the transcript row's inline state is untouched.
public sealed class ToolPreviewCall : INotifyPropertyChanged
{
    private const int DetailResultLines = 12;
    private readonly WorkspaceViewModel workspace;
    private bool detailsOpen, rawOpen, loading, loaded, isError;
    private string? result;
    private ToolDetailDisplay? detailDisplay;

    internal ToolPreviewCall(WorkspaceViewModel workspace, TranscriptRow row)
    {
        this.workspace = workspace;
        Row = row;
    }

    internal TranscriptRow Row { get; private set; }
    internal int Position { get; private set; }

    public string Heading => $"{Position}. {TranscriptPresentation.Describe(Row)}";
    public string Status => TranscriptPresentation.Status(Row) is { Length: > 0 } status
        ? status
        : isError ? "failed" : Row.IsStreaming ? "running…" : "done";
    public bool IsError => isError || Row.DetailIsError;
    public bool CanShowDetails => !string.IsNullOrEmpty(Row.ToolUseId);
    public bool DetailsOpen => detailsOpen;
    public bool RawOpen => detailsOpen && rawOpen;
    public bool CanShowRaw => detailsOpen && loaded && !string.IsNullOrEmpty(result);
    public string DetailsToggleText => detailsOpen ? "▾" : "▸";
    public string RawToggleText => rawOpen ? "Hide raw output" : "Show raw output";

    /// Arguments and a bounded excerpt of the result; the full result is the raw output.
    public ToolDetailDisplay? Details => loading ? LoadingDisplay : detailDisplay;
    private static readonly ToolDetailDisplay LoadingDisplay = new("Loading…");

    private static ToolDetailDisplay Display(string tool, string? args, string? result, bool error)
    {
        if (args == null) return new("(no details)");
        var excerpt = result ?? "";
        string? suffix = null;
        int cut = -1;
        for (int i = 0; i < DetailResultLines; i++)
        {
            cut = excerpt.IndexOf('\n', cut + 1);
            if (cut < 0) break;
        }
        if (cut >= 0)
        {
            int remaining = 0;
            foreach (var c in excerpt.AsSpan(cut)) if (c == '\n') remaining++;
            suffix = $"\n… {remaining} more lines in raw output";
            excerpt = excerpt[..cut];
        }
        var formatted = ToolDetailText.Format(tool, args, excerpt, error);
        if (formatted != null)
        {
            if (suffix != null) formatted.Add(new(suffix, "Muted"));
            return new("", formatted);
        }
        var separator = error ? "\nError: " : excerpt.Length > 0 ? "\n" : "";
        return new(args + separator + excerpt + suffix);
    }

    public string RawText => result ?? "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public void ToggleDetails()
    {
        detailsOpen = !detailsOpen;
        if (detailsOpen && !loaded && !loading) workspace.FetchPreviewDetail(this);
        Notify();
    }

    public void ToggleRaw()
    {
        if (!CanShowRaw) return;
        rawOpen = !rawOpen;
        Notify();
    }

    internal void Attach(TranscriptRow row, int position)
    {
        Row = row;
        Position = position;
        Notify();
    }

    internal void BeginLoad()
    {
        loading = true;
        Notify();
    }

    internal void Loaded(string? tool, string? detailArgs, string? detailResult, bool error)
    {
        detailDisplay = Display(ToolDetailText.Name(tool, Row), detailArgs, detailResult, error);
        (result, isError, loading, loaded) = (detailResult, error, false, true);
        Notify();
    }

    internal void LoadFailed()
    {
        loading = false;
        detailsOpen = false;
        Notify();
    }

    internal void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}

public sealed partial class WorkspaceViewModel
{
    // A tool tab is a PreviewTab keyed by the run's first call; BlockIndex marks it apart from images.
    internal const int ToolPreviewBlock = -2;
    // Examined groups per chat: first call id -> calls (keyed by call id, so state survives reloads).
    private readonly Dictionary<string, Dictionary<string, Dictionary<string, ToolPreviewCall>>> toolPreviews = new();
    private readonly Dictionary<string, int> toolPreviewCounters = new();
    private IReadOnlyList<ToolPreviewCall> toolPreviewCalls = [];
    private TranscriptRows? observedRows;

    /// Raised when the preview pane should be shown even if it is currently hidden.
    internal event Action? RevealPreview;

    /// True when the active preview tab is an examined tool group rather than an image.
    public bool ShowingToolPreview => ActiveToolTab() != null;
    public IReadOnlyList<ToolPreviewCall> ToolPreviewCalls => toolPreviewCalls;

    /// Opens a folded run of tool calls in the right preview pane: ordered calls with
    /// status and on-demand details. Inline expansion and chat selection are not changed.
    public void ExamineToolGroup(TranscriptRow row)
    {
        if (Selected is not { } chat || !row.IsToolGroup) return;
        var members = Transcript.ToolGroupMembers(row);
        if (members.Count == 0) return;
        CancelMarkdownLinkRequest();
        var firstId = members[0].Id;
        var groups = toolPreviews.TryGetValue(chat.Id, out var owned) ? owned : toolPreviews[chat.Id] = new();
        if (!groups.ContainsKey(firstId)) groups[firstId] = new(StringComparer.Ordinal);
        var items = previewItems.TryGetValue(chat.Id, out var list) ? list : previewItems[chat.Id] = [];
        var tab = items.FirstOrDefault(t => t.BlockIndex == ToolPreviewBlock && t.TurnId == firstId);
        if (tab == null)
        {
            toolPreviewCounters.TryGetValue(chat.Id, out var count);
            toolPreviewCounters[chat.Id] = count + 1;
            tab = new PreviewTab($"Tool calls {count + 1}", firstId, ToolPreviewBlock, active: false);
            items.Add(tab);
        }
        activePreview = tab;
        SetPreviewImage(null); // publishes the tool preview
        Changed(nameof(PreviewTabs));
        RevealPreview?.Invoke();
    }

    private PreviewTab? ActiveToolTab() =>
        activePreview is { BlockIndex: ToolPreviewBlock } tab && Selected is { } chat &&
        previewItems.TryGetValue(chat.Id, out var items) && items.Any(t => ReferenceEquals(t, tab)) ? tab : null;

    // Called whenever the preview content may have switched (tab, chat or image change).
    private void PublishToolPreview()
    {
        Observe(ActiveToolTab() != null ? Transcript : null);
        var calls = CurrentToolCalls();
        if (!calls.SequenceEqual(toolPreviewCalls))
        {
            toolPreviewCalls = calls;
            Changed(nameof(ToolPreviewCalls));
        }
        Changed(nameof(ShowingToolPreview));
    }

    private IReadOnlyList<ToolPreviewCall> CurrentToolCalls()
    {
        if (ActiveToolTab() is not { } tab || Selected is not { } chat ||
            !toolPreviews.TryGetValue(chat.Id, out var groups) || !groups.TryGetValue(tab.TurnId, out var state)) return [];
        var rows = Transcript;
        IReadOnlyList<TranscriptRow> members = [];
        var index = rows.Display.IndexOfId(TranscriptPresentation.GroupIdPrefix + tab.TurnId);
        if (index >= 0 && rows.Display[index] is { IsToolGroup: true } summary) members = rows.ToolGroupMembers(summary);
        if (members.Count == 0)
            // The run is no longer folded (or not loaded yet): keep the calls still in this transcript.
            members = state.Values.OrderBy(c => c.Position).Select(c => rows.Find(c.Row.Id)).OfType<TranscriptRow>().ToArray();
        var calls = new ToolPreviewCall[members.Count];
        for (int i = 0; i < members.Count; i++)
        {
            var member = members[i];
            if (!state.TryGetValue(member.Id, out var call)) state[member.Id] = call = new(this, member);
            call.Attach(member, i + 1);
            calls[i] = call;
        }
        return calls;
    }

    // Follow the selected transcript while a tool tab shows, so running calls stay current.
    private void Observe(TranscriptRows? rows)
    {
        if (ReferenceEquals(observedRows, rows)) return;
        if (observedRows != null)
        {
            observedRows.Updated -= ToolRowUpdated;
            observedRows.Inserted -= ToolRowsInserted;
            observedRows.Regrouped -= PublishToolPreview;
        }
        observedRows = rows;
        if (rows != null)
        {
            rows.Updated += ToolRowUpdated;
            rows.Inserted += ToolRowsInserted;
            rows.Regrouped += PublishToolPreview;
        }
    }

    private void ToolRowUpdated(TranscriptRow row)
    {
        if (row.Kind == TranscriptKind.Tool || row.IsToolGroup) PublishToolPreview();
    }

    private void ToolRowsInserted(int _) => PublishToolPreview();

    internal void FetchPreviewDetail(ToolPreviewCall call)
    {
        var row = call.Row;
        if (row.HasDetail)
        {
            // The inline chevron already fetched this call; reuse it without touching the row.
            call.Loaded(row.DetailToolName, row.DetailArgs, row.DetailResult, row.DetailIsError);
            return;
        }
        var chat = Selected;
        if (string.IsNullOrEmpty(row.ToolUseId) || Viewing || chat == null || !Owns(chat.Id) ||
            agent is not IToolDetailSession session)
        {
            Status = "Not sent. Tool detail needs your own chat.";
            call.LoadFailed();
            return;
        }
        call.BeginLoad();
        _ = FetchPreviewDetailAsync(call, session, chat.Id, row.ToolUseId);
    }

    private async Task FetchPreviewDetailAsync(ToolPreviewCall call, IToolDetailSession session, string chatId, string toolUseId)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var detail = await session.ReadToolCallAsync(chatId, toolUseId, timeout.Token);
            call.Loaded(detail?.ToolName, detail?.ArgsJson, detail?.Result, detail?.IsError ?? false);
        }
        catch (Exception error) when (error is OperationCanceledException or RpcException or InvalidOperationException or IOException)
        {
            if (error is not OperationCanceledException && ReferenceEquals(agent, session) && Selected?.Id == chatId)
                Status = "Tool detail is not available.";
            call.LoadFailed();
        }
    }
}
