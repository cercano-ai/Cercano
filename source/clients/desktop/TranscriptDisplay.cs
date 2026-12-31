using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cercano.Desktop;

/// <summary>
/// Display-only projection of transcript rows into Markdown blocks. Row text is
/// never mutated; rendering goes through the same text/run controls as
/// assistant Markdown (no HTML, no images). Info links use the transcript's safe
/// link routing; tool rows launch no hyperlinks.
/// </summary>
internal static partial class TranscriptDisplay
{
    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // Host bookkeeping envelopes, e.g. "<host:task-completions>\n[...]\n</host:task-completions>".
    [GeneratedRegex(@"\A<host:([a-z0-9][a-z0-9_-]*)>\n(.*?)\n?</host:\1>[ \t]*(?:\n|\z)", RegexOptions.Singleline)]
    private static partial Regex Envelope();

    // Bare snake_case tool identifiers (task_inspect) in host prose.
    [GeneratedRegex(@"(?<![\w`])[a-z][a-z0-9]*(?:_[a-z0-9]+)+(?![\w`])")]
    private static partial Regex Identifier();

    /// Whether the row renders through Markdown blocks rather than the flat body.
    internal static bool UsesBlocks(TranscriptRow row) => row.Blocks == null &&
        (row.Kind == TranscriptKind.Info || IsPause(row) || (row.Kind == TranscriptKind.Tool && row.ToolUseId != null));

    // A pause block can gain or lose its question while shown, so it always gets a block panel.
    private static bool IsPause(TranscriptRow row) => row is { Kind: TranscriptKind.Error, Heading: not null };

    /// Blocks for a row; null keeps the literal monospace body (collapsed tool rows).
    internal static IReadOnlyList<MarkdownBlock>? Blocks(TranscriptRow row) => row.Kind switch
    {
        TranscriptKind.Info => Info(row.Text),
        TranscriptKind.Error when row.Alert is { } alert => Alert(alert),
        _ => null
    };

    // Parsed separately, so unclosed Markdown in the question cannot swallow the rest. The
    // reason stays literal, as in a pause without a question.
    private static IReadOnlyList<MarkdownBlock> Alert(PauseAlert alert)
    {
        var blocks = new List<MarkdownBlock>(Info(alert.Question));
        if (alert.Reason.Length != 0)
            blocks.Add(new MarkdownParagraph([new(PauseAlert.ReasonLabel, MarkdownStyle.Strong), new(alert.Reason)]));
        blocks.Add(new MarkdownParagraph([new(alert.Status)]));
        return blocks;
    }

    internal static IReadOnlyList<MarkdownBlock> Info(string text)
    {
        var normalized = text.Replace("\r\n", "\n");
        var match = Envelope().Match(normalized);
        if (!match.Success) return MarkdownText.Parse(text);
        var blocks = new List<MarkdownBlock> { Payload(match.Groups[2].Value) };
        var rest = normalized[match.Length..];
        foreach (var block in MarkdownText.Parse(rest))
            blocks.Add(block is MarkdownParagraph p ? new MarkdownParagraph(CodeIdentifiers(p.Runs)) : block);
        return blocks;
    }

    // Valid JSON is pretty-printed with a json label; anything else stays verbatim code.
    private static MarkdownCodeBlock Payload(string raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            return new MarkdownCodeBlock("json", JsonSerializer.Serialize(document.RootElement, Indented));
        }
        catch (JsonException)
        {
            return new MarkdownCodeBlock("", raw);
        }
    }

    private static IReadOnlyList<MarkdownRun> CodeIdentifiers(IReadOnlyList<MarkdownRun> runs)
    {
        var output = new List<MarkdownRun>();
        foreach (var run in runs)
        {
            if (run.Code || run.Link) { output.Add(run); continue; }
            int at = 0;
            foreach (Match m in Identifier().Matches(run.Text))
            {
                if (m.Index > at) output.Add(run with { Text = run.Text[at..m.Index] });
                output.Add(run with { Text = m.Value, Code = true });
                at = m.Index + m.Length;
            }
            if (at < run.Text.Length) output.Add(run with { Text = run.Text[at..] });
        }
        return output;
    }
}
