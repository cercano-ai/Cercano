namespace Cercano.Desktop;

/// Automatic preview of images the assistant created during a live turn.
///
/// Trigger: <see cref="TurnOutput.AssistantCompleted"/> — raised once when an assistant
/// reply row created by the live stream of this turn stops streaming. Its finished
/// Markdown is parsed with the transcript parser; local image references
/// (<c>![alt](path)</c>) and local links to image files (<c>[text](path.png)</c>)
/// that pass <see cref="ReplyImages.IsLocalReference"/> are read with
/// <see cref="ReplyImages.ReadAsync"/> (working-folder confinement, linked-folder
/// refusal, validated image reader). A file counts as assistant-created only when
/// it was last written after the turn started. Nothing is scanned, no tool output
/// or shell command is parsed, and no external viewer is ever launched.
public sealed partial class WorkspaceViewModel
{
    // Coarse filesystem timestamps (FAT: 2 s) must not hide a file written right at turn start.
    private static readonly TimeSpan CreatedSlack = TimeSpan.FromSeconds(2);

    internal sealed class AutoPreviewTurn(DateTime startedUtc, PreviewTab? baseline)
    {
        public DateTime StartedUtc { get; } = startedUtc;
        // The tab the user last saw this turn chose for them; any other active tab is a manual choice.
        public PreviewTab? Baseline { get; set; } = baseline;
    }

    /// Image references a finished assistant reply presents, in reply order, without duplicates.
    internal static IReadOnlyList<string> PresentedImages(string markdown)
    {
        var found = new List<string>();
        foreach (var block in MarkdownText.Parse(markdown))
        {
            IReadOnlyList<MarkdownRun> runs = block switch
            {
                MarkdownParagraph p => p.Runs, MarkdownHeading h => h.Runs, MarkdownQuote q => q.Runs,
                MarkdownItem it => it.Runs, MarkdownTable t => [..t.Header.SelectMany(c => c), ..t.Rows.SelectMany(r => r.SelectMany(c => c))],
                _ => []
            };
            foreach (var run in runs)
                if (run is { Link: true, Code: false, Url: { } url } && ReplyImages.IsLocalReference(url) && !found.Contains(url))
                    found.Add(url);
        }
        return found;
    }

    private async Task AutoOpenReplyImages(ChatSummary chat, TranscriptRows rows, TranscriptRow row, AutoPreviewTurn turn)
    {
        if (row.Kind != TranscriptKind.Assistant) return;
        var references = PresentedImages(row.Text);
        if (references.Count == 0) return;
        var folder = rows.DevWorkDir;
        if (!Path.IsPathFullyQualified(folder)) return;
        var first = true;
        foreach (var reference in references.Take(16))
        {
            SavedBlock? image;
            try { image = await ReplyImages.ReadAsync(folder, reference, lifetime); }
            catch (OperationCanceledException) { return; }
            if (image == null || !CreatedDuring(folder, reference, turn.StartedUtc)) continue;
            // Only the chat being looked at, while it still shows this turn's rows.
            if (Selected?.Id != chat.Id || !ReferenceEquals(Transcript, rows) ||
                !ReferenceEquals(Transcript.Find(row.Id), row)) return;
            if (previewItems.TryGetValue(chat.Id, out var items) &&
                items.Any(t => t.TurnId == row.Id && t.Reference == reference)) continue;
            replyImages[(row.Id, reference)] = image;
            // The first image of a reply takes the pane unless the user picked another tab this turn.
            var activate = first && (activePreview == null || ReferenceEquals(activePreview, turn.Baseline));
            ShowPreviewItem(chat, row.Id, -1, reference, image, activate);
            if (activate)
            {
                turn.Baseline = activePreview;
                AutoRevealPreview?.Invoke();
            }
            first = false;
        }
    }

    private static bool CreatedDuring(string folder, string reference, DateTime startedUtc)
    {
        try
        {
            var written = File.GetLastWriteTimeUtc(Path.GetFullPath(Path.Combine(folder, reference)));
            return written >= startedUtc - CreatedSlack;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// Raised when an automatically opened reply image should be shown; unlike
    /// <see cref="RevealPreview"/> it never overrides a preview pane the user hid.
    internal event Action? AutoRevealPreview;
}
