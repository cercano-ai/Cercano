namespace Cercano.Desktop;

/// One open preview item (study Preview tab): which saved block it shows.
public sealed record PreviewTab(string Name, string TurnId, int BlockIndex, bool Active);

public sealed partial class WorkspaceViewModel
{
    private const int HistoryImageBudget = 64 * 1024 * 1024;
    private static readonly SavedBlock HistoryImageLimit = new("[Image exceeds saved history limit]", "text/plain", null);
    // Preview tabs per chat (study PreviewState): every opened image stays in
    // a tab; the active tab feeds the preview surface.
    private readonly Dictionary<string, List<PreviewTab>> previewItems = new();
    private readonly Dictionary<string, int> previewCounters = new();
    private SavedBlock? previewImage;
    private PreviewTab? activePreview;
    private string dimensionsText = "";

    public SavedBlock? PreviewImage => previewImage;

    public IReadOnlyList<PreviewTab> PreviewTabs =>
        Selected is { } chat && previewItems.TryGetValue(chat.Id, out var items)
            ? items.Select(t => t with { Active = ReferenceEquals(t, activePreview) }).ToArray()
            : Array.Empty<PreviewTab>();
    public string DimensionsText => dimensionsText;

    /// The bytes of the previewed image, for open-externally.
    internal SavedBlock? PreviewTabBlock(PreviewTab tab) =>
        Transcript.Find(tab.TurnId) is { } row ? ImageAt(row, tab.BlockIndex) : null;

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
        // The bound tab may be a projection copy; identity is (turn, block).
        var index = items.FindIndex(t => t.TurnId == tab.TurnId && t.BlockIndex == tab.BlockIndex);
        if (index < 0) return;
        var stored = items[index];
        items.RemoveAt(index);
        // The study hands focus to the previous tab when the active one closes.
        if (ReferenceEquals(activePreview, stored))
        {
            activePreview = items.Count == 0 ? null : items[Math.Clamp(index - 1, 0, items.Count - 1)];
            PublishActiveBlock();
        }
        Changed(nameof(PreviewTabs));
    }

    public void ActivatePreviewTab(PreviewTab tab)
    {
        if (Selected is not { } chat || !previewItems.TryGetValue(chat.Id, out var items)) return;
        var stored = items.FirstOrDefault(t => t.TurnId == tab.TurnId && t.BlockIndex == tab.BlockIndex);
        if (stored == null || ReferenceEquals(activePreview, stored)) return;
        activePreview = stored;
        PublishActiveBlock();
        Changed(nameof(PreviewTabs));
    }

    private void SetPreviewImage(SavedBlock? image)
    {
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
        var items = previewItems.TryGetValue(chat.Id, out var list) ? list : previewItems[chat.Id] = [];
        foreach (var existing in items)
            if (existing.TurnId == row.Id && existing.BlockIndex == blockIndex)
            {
                ActivatePreviewTab(existing);
                return;
            }
        previewCounters.TryGetValue(chat.Id, out var count);
        previewCounters[chat.Id] = count + 1;
        var tab = new PreviewTab($"Image {count + 1}", row.Id, blockIndex, Active: false);
        items.Add(tab);
        activePreview = tab;
        SetPreviewImage(image);
        Changed(nameof(PreviewTabs));
    }

    private void RestorePreview()
    {
        // Only a tab of the selected chat can stay active across switches.
        var belongsToChat = Selected is { } chat && previewItems.TryGetValue(chat.Id, out var owned) &&
                            owned.Any(t => ReferenceEquals(t, activePreview));
        if (!belongsToChat) activePreview = null;
        if (activePreview != null)
        {
            PublishActiveBlock();
            return;
        }
        if (Selected is { } selected && previewItems.TryGetValue(selected.Id, out var items))
            foreach (var tab in items)
                if (PreviewTabBlock(tab) is { Data: not null })
                {
                    activePreview = tab;
                    PublishActiveBlock();
                    return;
                }
    }

    private static SavedBlock? ImageAt(TranscriptRow row, int index) =>
        row.Blocks is { } blocks && (uint)index < (uint)blocks.Count && blocks[index].Data != null
            ? blocks[index] : null;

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

    private static (List<TranscriptRow> Rows, int Remaining) ProjectHistoryPage(HistoryPage page, int remaining,
        Action<TranscriptRow, int> openImage, Action<TranscriptRow, bool>? toggleDetail, CancellationToken token)
    {
        var rows = new List<TranscriptRow>(page.Turns.Count);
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
                var saved = SavedBlocks.Read(turn, out var hasImages);
                if (hasImages)
                    blocks = LimitUserImages(saved, ref remaining);
                else if (string.IsNullOrWhiteSpace(text))
                {
                    // Compacted prompts can have text only in the saved blocks.
                    text = string.Concat(saved.Select(block => block.Text));
                    if (string.IsNullOrWhiteSpace(text)) continue; // Tool results are not prompts.
                }
            }
            var row = new TranscriptRow(turn.Id, kind, text, blocks, openImage);
            // Attach the first tool_use id of the turn, matching only rows within one turn.
            if (kind is TranscriptKind.Assistant or TranscriptKind.Tool &&
                FirstToolUseId(turn) is { } toolUseId)
            {
                row.ToolUseId = toolUseId;
                row.ToggleDetail = toggleDetail;
            }
            rows.Add(row);
        }
        return (rows, remaining);
    }

    private static string? FirstToolUseId(global::Agent.PersistedTurn turn)
    {
        if (string.IsNullOrWhiteSpace(turn.ContentJson)) return null;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(turn.ContentJson);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) return null;
            foreach (var block in document.RootElement.EnumerateArray())
                if (block.ValueKind == System.Text.Json.JsonValueKind.Object &&
                    block.TryGetProperty("type", out var type) &&
                    type.ValueKind == System.Text.Json.JsonValueKind.String && type.GetString() == "tool_use" &&
                    block.TryGetProperty("id", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.String)
                    return id.GetString();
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
