using System.Text.Json;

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

    private static (List<TranscriptRow> Rows, int Remaining) ProjectHistoryPage(HistoryPage page, int remaining,
        Action<TranscriptRow, int> openImage, CancellationToken token)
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
            rows.Add(new(turn.Id, kind, turn.Content, blocks, openImage));
        }
        return (rows, remaining);
    }

    private static IReadOnlyList<SavedBlock>? ProjectUserBlocks(global::Agent.PersistedTurn turn, ref int remaining)
    {
        var blocks = SavedBlocks.Read(turn);
        SavedBlock[]? capped = null;
        var hasImage = false;
        foreach (var (block, index) in blocks.Select((block, index) => (block, index)))
        {
            if (block.Data is not { } data) continue;
            hasImage = true;
            if (data.Length <= remaining)
                remaining -= data.Length; // Encoded raster bytes, not decoded bitmap memory.
            else
                (capped ??= blocks.ToArray())[index] = HistoryImageLimit;
        }
        if (capped != null) return Array.AsReadOnly(capped);
        return hasImage || HasImagePlaceholder(blocks, turn.ContentJson) ? blocks : null;
    }

    private static bool HasImagePlaceholder(IReadOnlyList<SavedBlock> blocks, string json)
    {
        // SavedBlocks represents placeholders as plain text. Check the source block type only in
        // the ambiguous case, so user text that happens to match a placeholder stays flat.
        if (!blocks.Any(block => block.Text is "[Image unavailable]" or "[Image exceeds saved turn limit]"))
            return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return false;
            foreach (var block in document.RootElement.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object || !block.TryGetProperty("type", out var type) ||
                    type.ValueKind != JsonValueKind.String) continue;
                try { if (type.ValueEquals("image"u8)) return true; }
                catch (InvalidOperationException) { /* Invalid escaped surrogate, as in SavedBlocks.Read. */ }
            }
        }
        catch (JsonException) { /* SavedBlocks fell back to flat text. */ }
        return false;
    }
}
