using System.Collections.ObjectModel;
using System.ComponentModel;

namespace Cercano.Desktop;

/// One open item in the per-chat preview strip.
public sealed class PreviewTab(string name, string turnId, int blockIndex, bool active, string? reference = null)
    : INotifyPropertyChanged
{
    public string Name { get; } = name;
    public string TurnId { get; } = turnId;
    public int BlockIndex { get; } = blockIndex;
    public string? Reference { get; } = reference;
    private bool isActive = active;
    public bool Active
    {
        get => isActive;
        internal set
        {
            if (isActive == value) return;
            isActive = value;
            PropertyChanged?.Invoke(this, new(nameof(Active)));
        }
    }
    public bool IsTool => BlockIndex == WorkspaceViewModel.ToolPreviewBlock;
    public bool IsDocument => Document != null;
    public bool IsBrowser => BlockIndex == WorkspaceViewModel.BrowserPreviewBlock;
    public bool IsImage => !IsTool && !IsDocument && !IsBrowser;
    internal DocumentPreview? Document { get; set; }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// A reply image an inline thumbnail read (validated by ReplyImages) for one transcript and folder.
internal sealed record ReplyThumbnailSource(TranscriptRows Transcript, string Folder, SavedBlock Image);

public sealed partial class WorkspaceViewModel
{
    private const int HistoryImageBudget = 64 * 1024 * 1024;
    private static readonly SavedBlock HistoryImageLimit = new("[Image exceeds saved history limit]", "text/plain", null);
    // Preview tabs per chat (study PreviewState): every opened image stays in
    // a tab; the active tab feeds the preview surface.
    private readonly Dictionary<string, ObservableCollection<PreviewTab>> previewItems = new();
    private readonly Dictionary<string, PreviewTab> activePreviews = new();
    private readonly Dictionary<string, int> previewCounters = new();
    private SavedBlock? previewImage;
    private PreviewTab? activePreview
    {
        get => Selected is { } chat ? activePreviews.GetValueOrDefault(chat.Id) : null;
        set
        {
            if (Selected is not { } chat || ReferenceEquals(activePreview, value)) return;
            var previous = activePreview;
            if (value == null) activePreviews.Remove(chat.Id);
            else activePreviews[chat.Id] = value;
            if (previous != null) previous.Active = false;
            if (value != null) value.Active = true;
        }
    }
    private string dimensionsText = "";

    public SavedBlock? PreviewImage => previewImage;

    public IReadOnlyList<PreviewTab> PreviewTabs =>
        Selected is { } chat && previewItems.TryGetValue(chat.Id, out var items)
            ? items
            : Array.Empty<PreviewTab>();
    public string DimensionsText => dimensionsText;

    /// The bytes of the previewed image, for open-externally.
    internal SavedBlock? PreviewTabBlock(PreviewTab tab) =>
        tab.IsImage && Transcript.Find(tab.TurnId) is { } row
            ? tab.Reference is { } reference ? replyImages.GetValueOrDefault((row.Id, reference)) : ImageAt(row, tab.BlockIndex)
            : null;

    internal void SetPreviewDimensions(string text)
    {
        if (dimensionsText == text) return;
        dimensionsText = text;
        Changed(nameof(DimensionsText));
    }

    public void ClosePreview()
    {
        if (activePreview is { } tab) ClosePreviewTab(tab);
    }

    public void ClosePreviewTab(PreviewTab tab)
    {
        if (Selected is not { } chat || !previewItems.TryGetValue(chat.Id, out var items)) return;
        var index = items.IndexOf(tab);
        if (index < 0) return;
        CancelMarkdownLinkRequest();
        var stored = items[index];
        items.RemoveAt(index);
        if (stored.IsImage && stored.Reference is { } reference) replyImages.Remove((stored.TurnId, reference));
        if (stored.BlockIndex == ToolPreviewBlock && toolPreviews.TryGetValue(chat.Id, out var groups)) groups.Remove(stored.TurnId);
        CloseBrowserTab(chat.Id, stored);
        // The study hands focus to the previous tab when the active one closes.
        if (ReferenceEquals(activePreview, stored))
        {
            activePreview = items.Count == 0 ? null : items[Math.Clamp(index - 1, 0, items.Count - 1)];
            PublishActiveBlock();
        }
        else SyncBrowserSelection();
        Changed(nameof(PreviewTabs));
    }

    public void ActivatePreviewTab(PreviewTab tab)
    {
        if (Selected is not { } chat || !previewItems.TryGetValue(chat.Id, out var items)) return;
        if (!items.Contains(tab)) return;
        CancelMarkdownLinkRequest();
        if (ReferenceEquals(activePreview, tab)) return;
        activePreview = tab;
        PublishActiveBlock();
        Changed(nameof(PreviewTabs));
    }

    private void SetPreviewImage(SavedBlock? image)
    {
        PublishToolPreview();
        PublishDocumentPreview();
        SyncBrowserSelection();
        Changed(nameof(PreviewTabs));
        if (ReferenceEquals(previewImage, image)) return;
        previewImage = image;
        SetPreviewDimensions("");
        Changed(nameof(PreviewImage));
    }

    private void PublishActiveBlock()
    {
        if (activePreview != null && PreviewTabBlock(activePreview) is { } image)
            SetPreviewImage(image);
        else
            SetPreviewImage(null);
    }

    private void OpenImage(TranscriptRow row, int blockIndex)
    {
        if (Selected is not { } chat || !ReferenceEquals(Transcript.Find(row.Id), row) ||
            ImageAt(row, blockIndex) is not { } image) return;
        CancelMarkdownLinkRequest();
        ShowPreviewItem(chat, row.Id, blockIndex, null, image);
    }

    // Opens (or re-activates) one preview tab in place; the transcript is untouched.
    // activate: false adds the tab without switching the pane (automatic opens keep manual choices).
    private void ShowPreviewItem(ChatSummary chat, string turnId, int blockIndex, string? reference, SavedBlock image,
        bool activate = true)
    {
        var items = previewItems.TryGetValue(chat.Id, out var list) ? list : previewItems[chat.Id] = [];
        foreach (var existing in items)
            if (existing.TurnId == turnId && existing.BlockIndex == blockIndex && existing.Reference == reference)
            {
                if (activate && !ReferenceEquals(activePreview, existing))
                {
                    activePreview = existing;
                    SetPreviewImage(image);
                }
                else if (activate) SetPreviewImage(image);
                return;
            }
        previewCounters.TryGetValue(chat.Id, out var count);
        previewCounters[chat.Id] = count + 1;
        var tab = new PreviewTab($"Image {count + 1}", turnId, blockIndex, active: false, reference);
        items.Add(tab);
        if (activate)
        {
            activePreview = tab;
            SetPreviewImage(image);
        }
        Changed(nameof(PreviewTabs));
    }

    // Images referenced by assistant replies, keyed by (turn, relative path); only open tabs keep bytes.
    private readonly Dictionary<(string TurnId, string Reference), SavedBlock> replyImages = new();

    /// Opens a local image referenced by an assistant reply in the preview pane.
    /// On explicit activation only, also accepts a hostless file URI outside
    /// the working folder. Both paths use the validated attachment reader.
    internal async Task OpenReplyImage(TranscriptRow row, string reference, ReplyThumbnailSource? loaded = null)
    {
        if (Selected is not { } chat || row.Kind != TranscriptKind.Assistant ||
            !ReferenceEquals(Transcript.Find(row.Id), row) || !ReplyImages.IsImageReference(reference)) return;
        // An inline thumbnail already read this file through ReplyImages for this
        // transcript and folder: open it now instead of re-reading.
        if (!replyImages.ContainsKey((row.Id, reference)) && loaded is { } source &&
            ReferenceEquals(source.Transcript, Transcript) && source.Folder == ReplyImageFolder)
            replyImages[(row.Id, reference)] = source.Image;
        if (replyImages.TryGetValue((row.Id, reference), out var cached))
        {
            ShowPreviewItem(chat, row.Id, -1, reference, cached);
            RevealPreview?.Invoke();
            return;
        }
        var transcript = Transcript;
        var folder = transcript.DevWorkDir;
        var image = await ReplyImages.ReadAsync(folder, reference, lifetime, explicitClick: true);
        // The chat or transcript may have changed while the file was read.
        if (Selected?.Id != chat.Id || !ReferenceEquals(Transcript, transcript) ||
            Transcript.DevWorkDir != folder || !ReferenceEquals(Transcript.Find(row.Id), row)) return;
        if (image == null)
        {
            ReportStatus($"Image not available: {reference}");
            return;
        }
        replyImages[(row.Id, reference)] = image;
        ShowPreviewItem(chat, row.Id, -1, reference, image);
        RevealPreview?.Invoke();
    }

    // Laid-out source sizes of inline reply images, so a reloaded row keeps its height and scroll place.
    internal Dictionary<(string TurnId, string Folder, string Reference), Avalonia.Size> ReplyImageSizes { get; } = new();

    /// True when this chat still has the image open in a preview tab: its bytes are already held.
    internal bool HasOpenReplyImage(TranscriptRow row, string reference) =>
        replyImages.ContainsKey((row.Id, reference)) &&
        PreviewTabs.Any(t => t.IsImage && t.TurnId == row.Id && t.Reference == reference);

    /// Decodes a bounded thumbnail for an inline reply image. Same validation as
    /// <see cref="OpenReplyImage"/> (local reference, chat working folder, validated
    /// reader); returns null when unsafe, unreadable, or the transcript changed.
    /// The caller owns the bitmap and the validated source for later activation.
    internal async Task<(Avalonia.Media.Imaging.Bitmap Bitmap, ReplyThumbnailSource Source)?> LoadReplyThumbnailAsync(
        TranscriptRow row, string reference, Avalonia.PixelSize bound, CancellationToken token, bool explicitClick = false)
    {
        if (row.Kind != TranscriptKind.Assistant || !ReplyImages.IsImageReference(reference) ||
            !ReferenceEquals(Transcript.Find(row.Id), row)) return null;
        var transcript = Transcript;
        var folder = ReplyImageFolder;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        // Outside files need a click; bytes still held for an open tab of this chat need no new read.
        if (!explicitClick && ReplyImages.WorkspacePath(folder, reference) == null &&
            !HasOpenReplyImage(row, reference)) return null;
        var image = replyImages.GetValueOrDefault((row.Id, reference)) ??
                    await ReplyImages.ReadAsync(folder, reference, linked.Token, explicitClick);
        if (image is not { Data: { } data } || !ReferenceEquals(Transcript, transcript) ||
            !ReferenceEquals(Transcript.Find(row.Id), row)) return null;
        try
        {
            var bitmap = await ImageDecoder.DecodeWithinAsync(data, image.MediaType, bound, linked.Token);
            if (ReferenceEquals(Transcript, transcript) && ReplyImageFolder == folder &&
                ReferenceEquals(Transcript.Find(row.Id), row) && !linked.IsCancellationRequested)
                return (bitmap, new ReplyThumbnailSource(transcript, folder, image));
            bitmap.Dispose();
            return null;
        }
        catch (InvalidDataException) { return null; }
    }

    /// Folder the reply thumbnails of the current transcript resolve against.
    internal string ReplyImageFolder => Transcript.DevWorkDir;

    private void RestorePreview()
    {
        if (activePreview != null)
        {
            PublishActiveBlock();
            return;
        }
        if (Selected is { } selected && previewItems.TryGetValue(selected.Id, out var items))
            foreach (var tab in items)
                if (tab.IsDocument || tab.IsTool || PreviewTabBlock(tab) is { Data: not null })
                {
                    activePreview = tab;
                    PublishActiveBlock();
                    return;
                }
    }

    private static SavedBlock? ImageAt(TranscriptRow row, int index)
    {
        if (index <= TranscriptRow.ToolImageBase)
            return row.ToolImages is { } tool && TranscriptRow.ToolImageBase - index is var i && i < tool.Count &&
                tool[i].Data != null ? tool[i] : null;
        return row.Blocks is { } blocks && (uint)index < (uint)blocks.Count && blocks[index].Data != null
            ? blocks[index] : null;
    }

    // Tool call rows of one chat load and the tool-result images seen so far, by tool_use_id.
    // Pages can arrive newest first, so a result may be read before its call.
    private sealed class ToolImageMatch
    {
        private readonly Dictionary<string, TranscriptRow> calls = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IReadOnlyList<SavedBlock>> pending = new(StringComparer.Ordinal);
        private readonly HashSet<string> ambiguous = new(StringComparer.Ordinal);

        private static void Detach(TranscriptRows rows, TranscriptRow row)
        {
            row.ClearToolImages();
            if (row.Expanded && ReferenceEquals(rows.Find(row.Id), row)) rows.Refresh(row);
        }

        // UI thread only, after the page's rows are in the transcript.
        internal void Apply(TranscriptRows rows, IEnumerable<TranscriptRow> page,
            IReadOnlyDictionary<string, IReadOnlyList<SavedBlock>> images, Action<TranscriptRow, int> open)
        {
            foreach (var row in page)
            {
                // Only expandable calls. An id on two call rows is ambiguous: neither gets images.
                if (row is not { Kind: TranscriptKind.Tool, ToolUseId: { Length: > 0 } id } || ambiguous.Contains(id)) continue;
                if (calls.Remove(id, out var other))
                {
                    ambiguous.Add(id);
                    pending.Remove(id);
                    if (other.ToolImages != null) Detach(rows, other);
                    continue;
                }
                calls.Add(id, row);
                if (pending.Remove(id, out var early)) Attach(rows, row, early, open);
            }
            foreach (var (id, list) in images)
            {
                if (ambiguous.Contains(id)) continue;
                if (calls.TryGetValue(id, out var row))
                {
                    if (row.ToolImages == null) Attach(rows, row, list, open);
                }
                else pending.TryAdd(id, list);
            }
        }

        private static void Attach(TranscriptRows rows, TranscriptRow row, IReadOnlyList<SavedBlock> images,
            Action<TranscriptRow, int> open)
        {
            row.SetToolImages(images, open);
            if (row.Expanded && ReferenceEquals(rows.Find(row.Id), row)) rows.Refresh(row);
        }
    }

    private static Action<TranscriptRow, int> CreateImageOpener(WorkspaceViewModel workspace)
    {
        // Detached rows don't keep their workspace (or any transcript) alive.
        var target = new WeakReference<WorkspaceViewModel>(workspace);
        return (row, index) =>
        {
            if (target.TryGetTarget(out var vm)) vm.OpenImage(row, index);
        };
    }

    private static Action<TranscriptRow, bool> CreateDetailToggle(WorkspaceViewModel workspace)
    {
        // Detached rows don't keep their workspace (or any transcript) alive.
        var target = new WeakReference<WorkspaceViewModel>(workspace);
        return (row, expand) =>
        {
            if (target.TryGetTarget(out var vm)) vm.RequestToolDetail(row, expand);
        };
    }

    private static (List<TranscriptRow> Rows, int Remaining, Dictionary<string, IReadOnlyList<SavedBlock>> ToolImages)
        ProjectHistoryPage(HistoryPage page, int remaining,
        Action<TranscriptRow, int> openImage, Action<TranscriptRow, bool>? toggleDetail, CancellationToken token)
    {
        var rows = new List<TranscriptRow>(page.Turns.Count);
        var toolImages = new Dictionary<string, IReadOnlyList<SavedBlock>>(StringComparer.Ordinal);
        foreach (var turn in page.Turns)
        {
            token.ThrowIfCancellationRequested();
            var kind = turn.Role switch
            {
                "user" => TranscriptKind.User,
                "assistant" => TranscriptKind.Assistant,
                "tool" => TranscriptKind.Tool,
                _ => TranscriptKind.Info
            };
            var text = turn.Content;
            // Host-authored completion wakes are model input, not transcript cards.
            if (kind == TranscriptKind.Info)
            {
                if (HostEnvelope.Visible(text) is not { } visible) continue;
                text = visible;
            }
            IReadOnlyList<SavedBlock>? blocks = null;
            if (kind == TranscriptKind.User)
            {
                // Tool-result images belong to their call, never to this (YOU) row.
                var results = new Dictionary<string, List<SavedBlock>>(StringComparer.Ordinal);
                var saved = SavedBlocks.Read(turn, out var hasImages, results);
                foreach (var (id, images) in results)
                    if (!toolImages.ContainsKey(id)) // duplicate ids within a chat: keep the first only
                        toolImages[id] = LimitUserImages(images, ref remaining);
                if (hasImages)
                    blocks = LimitUserImages(saved, ref remaining);
                else if (string.IsNullOrWhiteSpace(text))
                {
                    // Compacted prompts can have text only in the saved blocks.
                    text = string.Concat(saved.Select(block => block.Text));
                    if (string.IsNullOrWhiteSpace(text)) continue; // Tool results are not prompts.
                }
            }
            else if (kind == TranscriptKind.Assistant)
            {
                // Reply image blocks render as thumbnails under the Markdown text and
                // share the user-image history budget; the text stays turn.Content.
                var saved = SavedBlocks.Read(turn, out var hasImages);
                // Only images and their placeholders: the Markdown body already shows the text.
                if (hasImages) blocks = LimitUserImages(saved, ref remaining)
                    .Where(b => b.Data != null || SavedBlocks.IsImagePlaceholder(b) || ReferenceEquals(b, HistoryImageLimit))
                    .ToArray();
            }
            if (kind == TranscriptKind.Assistant && ToolUses(turn) is { Count: > 0 } calls)
            {
                // A saved assistant turn holds its prose plus each tool_use block. Show the prose
                // (and reply images) once, then every call as its own expandable tool row in block
                // order. Only the tool name is shown: arguments stay behind the owner-only detail
                // fetch, and no duration is recorded for a call that was not observed live.
                var prose = !string.IsNullOrWhiteSpace(text) || blocks != null;
                if (prose) rows.Add(new TranscriptRow(turn.Id, kind, text, blocks, openImage));
                for (int i = 0; i < calls.Count; i++)
                    rows.Add(new TranscriptRow(!prose && i == 0 ? turn.Id : $"{turn.Id}#tool{i}",
                        TranscriptKind.Tool, TaskTranscript.ToolName(calls[i].Name))
                    {
                        ToolUseId = calls[i].Id, ToggleDetail = toggleDetail, Untimed = true
                    });
                continue;
            }
            // The agent blanks a turn when this client may not see what it held.
            if (string.IsNullOrWhiteSpace(text) && blocks == null && turn.ContentJson.Length == 0) continue;
            var row = new TranscriptRow(turn.Id, kind, text, blocks, openImage);
            // A tool turn carries one call: attach its tool_use id.
            if (kind == TranscriptKind.Tool && FirstToolUseId(turn) is { } toolUseId)
            {
                row.ToolUseId = toolUseId;
                row.ToggleDetail = toggleDetail;
            }
            rows.Add(row);
        }
        return (rows, remaining, toolImages);
    }

    private static string? FirstToolUseId(global::Agent.PersistedTurn turn) =>
        ToolUses(turn) is { Count: > 0 } calls ? calls[0].Id : null;

    // tool_use blocks with a non-empty string id, in order; nothing for malformed JSON.
    private static List<(string Id, string? Name)>? ToolUses(global::Agent.PersistedTurn turn)
    {
        if (string.IsNullOrWhiteSpace(turn.ContentJson)) return null;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(turn.ContentJson);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) return null;
            var calls = new List<(string, string?)>();
            foreach (var block in document.RootElement.EnumerateArray())
                if (block.ValueKind == System.Text.Json.JsonValueKind.Object &&
                    block.TryGetProperty("type", out var type) &&
                    type.ValueKind == System.Text.Json.JsonValueKind.String && type.GetString() == "tool_use" &&
                    block.TryGetProperty("id", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.String &&
                    id.GetString() is { Length: > 0 } value)
                    calls.Add((value, block.TryGetProperty("name", out var name) &&
                        name.ValueKind == System.Text.Json.JsonValueKind.String ? name.GetString() : null));
            return calls;
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException) { }
        return null;
    }

    private static IReadOnlyList<SavedBlock> LimitUserImages(IReadOnlyList<SavedBlock> blocks, ref int remaining)
    {

        SavedBlock[]? capped = null;
        foreach (var (block, index) in blocks.Select((block, index) => (block, index)))
        {
            if (block.Data is not { } data) continue;
            if (data.Length <= remaining)
                remaining -= data.Length; // Encoded raster bytes, not decoded bitmap memory.
            else
                (capped ??= blocks.ToArray())[index] = HistoryImageLimit;
        }
        return capped != null ? Array.AsReadOnly(capped) : blocks;
    }
}
