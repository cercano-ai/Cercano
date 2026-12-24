namespace Cercano.Desktop;

public sealed partial class WorkspaceViewModel
{
    private const int HistoryImageBudget = 64 * 1024 * 1024;
    private static readonly SavedBlock HistoryImageLimit = new("[Image exceeds saved history limit]", "text/plain", null);
    private readonly Dictionary<string, (string TurnId, int BlockIndex)> imageBookmarks = new();
    private SavedBlock? previewImage;

    public SavedBlock? PreviewImage => previewImage;

    public void ClosePreview()
    {
        if (Selected is { } chat) imageBookmarks.Remove(chat.Id);
        SetPreviewImage(null);
    }

    private void SetPreviewImage(SavedBlock? image)
    {
        if (ReferenceEquals(previewImage, image)) return;
        previewImage = image;
        Changed(nameof(PreviewImage));
    }

    private void OpenImage(TranscriptRow row, int blockIndex)
    {
        if (Selected is not { } chat || !ReferenceEquals(Transcript.Find(row.Id), row) ||
            ImageAt(row, blockIndex) is not { } image) return;
        imageBookmarks[chat.Id] = (row.Id, blockIndex);
        SetPreviewImage(image);
    }

    private void RestorePreview()
    {
        if (previewImage == null && Selected is { } chat && imageBookmarks.TryGetValue(chat.Id, out var bookmark) &&
            Transcript.Find(bookmark.TurnId) is { } row && ImageAt(row, bookmark.BlockIndex) is { } image)
            SetPreviewImage(image);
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
            var blocks = kind == TranscriptKind.User ? ProjectUserBlocks(turn, ref remaining) : null;
            var row = new TranscriptRow(turn.Id, kind, turn.Content, blocks, openImage);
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

    private static IReadOnlyList<SavedBlock>? ProjectUserBlocks(global::Agent.PersistedTurn turn, ref int remaining)
    {
        var blocks = SavedBlocks.Read(turn, out var hasImageBlocks);
        if (!hasImageBlocks) return null;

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
