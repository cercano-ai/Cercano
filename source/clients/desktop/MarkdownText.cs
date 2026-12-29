namespace Cercano.Desktop;

[Flags]
internal enum MarkdownStyle { None = 0, Strong = 1, Emphasis = 2 }

// A single link can yield several styled runs. Reference identity distinguishes it
// from neighboring links even when they have the same destination.
internal sealed class MarkdownLink(string target)
{
    public string Target { get; } = target;
}

// One styled span of text inside a paragraph. Code spans are monospace.
internal sealed record MarkdownRun(
    string Text, MarkdownStyle Style = MarkdownStyle.None, bool Code = false, bool Link = false, string? Url = null,
    bool Image = false) // Image: a local reply image reference (ReplyImages); Url is the relative path
{
    public MarkdownLink? InteractiveLink { get; init; }
}

internal abstract record MarkdownBlock;

internal sealed record MarkdownParagraph(IReadOnlyList<MarkdownRun> Runs) : MarkdownBlock;
internal sealed record MarkdownHeading(int Level, IReadOnlyList<MarkdownRun> Runs) : MarkdownBlock;
internal sealed record MarkdownCodeBlock(string Language, string Text, bool Fenced = false) : MarkdownBlock;
internal sealed record MarkdownQuote(IReadOnlyList<MarkdownRun> Runs) : MarkdownBlock;
internal sealed record MarkdownItem(int Indent, bool Ordered, string Marker, IReadOnlyList<MarkdownRun> Runs) : MarkdownBlock;
internal sealed record MarkdownRule() : MarkdownBlock;

internal enum MarkdownAlign { None, Left, Center, Right }

// GFM pipe table: one alignment per column; every row (header included) has
// exactly Aligns.Count cells, each a list of inline runs.
internal sealed record MarkdownTable(
    IReadOnlyList<MarkdownAlign> Aligns,
    IReadOnlyList<IReadOnlyList<MarkdownRun>> Header,
    IReadOnlyList<IReadOnlyList<IReadOnlyList<MarkdownRun>>> Rows) : MarkdownBlock;

/// <summary>
/// Lightweight Markdown parser matching the terminal's Glamour element scope
/// (source/clients/cli/internal/theme/markdown.go): headings, emphasis, inline
/// code, fenced code blocks, lists, block quotes, links, horizontal rules and
/// GFM pipe tables.
/// Anything malformed or unclosed renders as literal text, so streaming input
/// degrades to plain text exactly like the current renderer — never worse.
/// </summary>
internal static class MarkdownText
{
    public static IReadOnlyList<MarkdownBlock> Parse(string text)
    {
        var blocks = new List<MarkdownBlock>();
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var paragraph = new List<string>();
        var quote = new List<string>();
        int i = 0;

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            blocks.Add(new MarkdownParagraph(ParseInlines(string.Join("\n", paragraph))));
            paragraph.Clear();
        }

        void FlushQuote()
        {
            if (quote.Count == 0) return;
            blocks.Add(new MarkdownQuote(ParseInlines(string.Join("\n", quote))));
            quote.Clear();
        }

        while (i < lines.Length)
        {
            var line = lines[i];

            // Fenced code block. An unclosed fence consumes the rest of the
            // text, which keeps streaming replies readable as code until the
            // closing fence arrives (Glamour behaves the same way).
            if (Fence(line) is { } open)
            {
                FlushParagraph();
                FlushQuote();
                var body = new List<string>();
                i++;
                while (i < lines.Length && !IsFenceClose(lines[i], open.Mark)) { body.Add(lines[i]); i++; }
                i++; // past the closing fence (or past the end)
                blocks.Add(new MarkdownCodeBlock(open.Info, string.Join("\n", body), Fenced: true));
                continue;
            }

            if (line.Trim().Length == 0)
            {
                FlushParagraph();
                FlushQuote();
                i++;
                continue;
            }

            if (Heading(line) is { } heading)
            {
                FlushParagraph();
                FlushQuote();
                blocks.Add(heading);
                i++;
                continue;
            }

            if (Rule(line))
            {
                FlushParagraph();
                FlushQuote();
                blocks.Add(new MarkdownRule());
                i++;
                continue;
            }

            if (QuoteLine(line) is { } quoted)
            {
                FlushParagraph();
                quote.Add(quoted);
                i++;
                continue;
            }

            if (Item(line) is { } item)
            {
                FlushParagraph();
                FlushQuote();
                // Items are single-line; indented continuation lines fall
                // through to paragraph handling on the next loop pass.
                blocks.Add(new MarkdownItem(item.Indent, item.Ordered, item.Marker, ParseInlines(item.Text)));
                i++;
                continue;
            }

            // Pipe table: a header row followed by a delimiter row with the
            // same column count. Like GFM, it may interrupt a paragraph.
            if (i + 1 < lines.Length && TableStart(line, lines[i + 1]) is { } aligns)
            {
                FlushParagraph();
                FlushQuote();
                var header = TableRow(line, aligns.Count);
                var rows = new List<IReadOnlyList<IReadOnlyList<MarkdownRun>>>();
                i += 2;
                while (i < lines.Length && lines[i].Trim().Length != 0 && lines[i].Contains('|') && Fence(lines[i]) == null)
                {
                    rows.Add(TableRow(lines[i], aligns.Count));
                    i++;
                }
                blocks.Add(new MarkdownTable(aligns, header, rows));
                continue;
            }

            FlushQuote();
            paragraph.Add(line.TrimStart());
            i++;
        }

        FlushParagraph();
        FlushQuote();
        return blocks;
    }

    private static int IndentOf(string line)
    {
        int n = 0;
        foreach (var c in line)
        {
            if (c == ' ') n++;
            else if (c == '\t') n += 4;
            else break;
        }
        return n;
    }

    // A closing fence is fence characters only — a line like "```js" inside a
    // block is content, not a closer.
    private static bool IsFenceClose(string line, char open)
    {
        var t = line.Trim();
        return t.Length >= 3 && t.Trim(open).Length == 0;
    }

    private sealed record FenceInfo(char Mark, string Info);

    // Returns the fence character when the line opens a code fence, else null.
    private static FenceInfo? Fence(string line)
    {
        var t = line.TrimStart();
        if (t.Length < 3) return null;
        var c = t[0];
        if (c is not ('`' or '~')) return null;
        int n = 0;
        while (n < t.Length && t[n] == c) n++;
        if (n < 3) return null;
        return t[^1] == c && t.Trim(c).Length != 0 ? null : new(c, t[n..].Trim());
    }

    private static MarkdownHeading? Heading(string line)
    {
        var t = line.TrimStart();
        if (t.Length == 0 || t[0] != '#') return null;
        int level = 0;
        while (level < t.Length && t[level] == '#' && level < 6) level++;
        if (level < t.Length && t[level] != ' ') return null; // "#tag" stays literal
        var text = t[level..].Trim();
        return new MarkdownHeading(level, ParseInlines(text));
    }

    private static bool Rule(string line)
    {
        var t = line.TrimStart();
        if (t.Length < 3) return false;
        var c = t[0];
        if (c is not ('-' or '*' or '_')) return false;
        var rest = t.Trim(c);
        return rest.Length == 0 && t.Length >= 3;
    }

    private static string? QuoteLine(string line)
    {
        var t = line.TrimStart();
        return t.StartsWith('>') ? (t.Length > 1 && t[1] == ' ' ? t[2..] : t[1..]) : null;
    }

    // Returns column alignments when header + delimiter open a pipe table.
    // A partially streamed delimiter ("|---") whose column count does not
    // match yet stays paragraph text until the row completes.
    private static IReadOnlyList<MarkdownAlign>? TableStart(string header, string delimiter)
    {
        if (!header.Contains('|') || !delimiter.Contains('|')) return null;
        var marks = SplitCells(delimiter);
        if (marks.Count == 0) return null;
        var aligns = new List<MarkdownAlign>(marks.Count);
        foreach (var raw in marks)
        {
            var m = raw.Trim();
            var left = m.StartsWith(':');
            var right = m.EndsWith(':') && m.Length > 1;
            var dashes = m.Trim(':');
            if (dashes.Length == 0 || dashes.Trim('-').Length != 0) return null;
            aligns.Add(left && right ? MarkdownAlign.Center : right ? MarkdownAlign.Right : left ? MarkdownAlign.Left : MarkdownAlign.None);
        }
        return SplitCells(header).Count == aligns.Count ? aligns : null;
    }

    // Body rows are padded or truncated to the header's column count (GFM).
    private static IReadOnlyList<IReadOnlyList<MarkdownRun>> TableRow(string line, int columns)
    {
        var cells = SplitCells(line);
        var row = new List<IReadOnlyList<MarkdownRun>>(columns);
        for (int c = 0; c < columns; c++)
            row.Add(c < cells.Count ? ParseInlines(cells[c].Trim()) : []);
        return row;
    }

    // Splits a table line on unescaped pipes outside code spans, dropping the
    // optional leading and trailing pipe. "\|" becomes a literal pipe.
    private static List<string> SplitCells(string line)
    {
        var t = line.Trim();
        var cells = new List<string>();
        var cell = new System.Text.StringBuilder();
        int i = 0;
        if (t.StartsWith('|')) i = 1;
        while (i < t.Length)
        {
            var c = t[i];
            if (c == '\\' && i + 1 < t.Length && t[i + 1] == '|') { cell.Append('|'); i += 2; continue; }
            if (c == '\\' && i + 1 < t.Length) { cell.Append(c).Append(t[i + 1]); i += 2; continue; }
            if (c == '`')
            {
                int n = 1;
                while (i + n < t.Length && t[i + n] == '`') n++;
                int close = t.IndexOf(new string('`', n), i + n, StringComparison.Ordinal);
                if (close > 0)
                {
                    cell.Append(t, i, close + n - i);
                    i = close + n;
                    continue;
                }
                cell.Append(t, i, n);
                i += n;
                continue;
            }
            if (c == '|')
            {
                cells.Add(cell.ToString());
                cell.Clear();
                i++;
                continue;
            }
            cell.Append(c);
            i++;
        }
        // A trailing pipe closes the last cell rather than opening an empty one.
        if (cell.Length > 0 || !t.EndsWith('|') || t.EndsWith("\\|")) cells.Add(cell.ToString());
        return cells;
    }

    private sealed record ParsedItem(int Indent, bool Ordered, string Marker, string Text);

    private static ParsedItem? Item(string line)
    {
        var indent = IndentOf(line);
        var t = line[indent..];
        if (t.Length == 0) return null;
        if (t[0] is '-' or '*' or '+')
        {
            if (t.Length == 1 || t[1] == ' ') return new(indent, false, t[0].ToString(), t[1..].Trim());
            return null;
        }
        int digits = 0;
        while (digits < t.Length && char.IsDigit(t[digits]) && digits < 9) digits++;
        if (digits == 0) return null;
        if (digits >= t.Length || t[digits] is not ('.' or ')')) return null;
        if (t.Length == digits + 1 || t[digits + 1] == ' ')
            return new(indent, true, t[..digits], t[(digits + 1)..].Trim());
        return null;
    }

    // Inline parsing. Escapes, code spans, emphasis, strong and links are
    // handled; everything else stays literal. Unclosed markers stay literal so
    // partial streaming text never loses characters.
    internal static IReadOnlyList<MarkdownRun> ParseInlines(string text)
    {
        var runs = new List<MarkdownRun>();
        var literal = new System.Text.StringBuilder();
        void Flush()
        {
            if (literal.Length > 0) { runs.Add(new(literal.ToString())); literal.Clear(); }
        }

        int i = 0;
        while (i < text.Length)
        {
            var c = text[i];

            if (c == '\\' && i + 1 < text.Length && text[i + 1] is
                '`' or '*' or '_' or '[' or ']' or '(' or ')' or '#' or '+' or '-' or '.' or '!' or '>' or '\\' or '~')
            {
                literal.Append(text[i + 1]);
                i += 2;
                continue;
            }

            if (c == '`')
            {
                var span = CodeSpan(text, i);
                if (span is { } code)
                {
                    Flush();
                    runs.Add(new(code.Text, Code: true));
                    i = code.End;
                    continue;
                }
            }

            if (c == '*' && Match(text, i, "***") is { } triple)
            {
                Flush();
                runs.AddRange(Nest(text[(i + 3)..triple.Start], MarkdownStyle.Strong | MarkdownStyle.Emphasis, null));
                i = triple.End;
                continue;
            }

            if (c == '*' && Match(text, i, "**") is { } strongEnd)
            {
                Flush();
                runs.AddRange(Nest(text[(i + 2)..strongEnd.Start], MarkdownStyle.Strong, null));
                i = strongEnd.End;
                continue;
            }

            if (c == '*' && Match(text, i, "*") is { } emphEnd)
            {
                Flush();
                runs.AddRange(Nest(text[(i + 1)..emphEnd.Start], MarkdownStyle.Emphasis, null));
                i = emphEnd.End;
                continue;
            }

            if (c == '_' && (i == 0 || !char.IsLetterOrDigit(text[i - 1])) &&
                Match(text, i, "_") is { } underEnd && (underEnd.End >= text.Length || !char.IsLetterOrDigit(text[underEnd.End])))
            {
                Flush();
                runs.AddRange(Nest(text[(i + 1)..underEnd.Start], MarkdownStyle.Emphasis, null));
                i = underEnd.End;
                continue;
            }

            if (c == '!' && i + 1 < text.Length && text[i + 1] == '[')
            {
                if (Link(text, i + 1, isImage: true) is { } image)
                {
                    // Local workspace images become clickable image runs; anything
                    // else (URLs, rooted paths) renders as literal source, never fetched.
                    if (ReplyImages.IsLocalReference(image.Url))
                    {
                        Flush();
                        runs.Add(new(image.Text.Length == 0 ? image.Url : image.Text, Link: true, Url: image.Url, Image: true));
                    }
                    else literal.Append(text[i..image.End]);
                    i = image.End;
                }
                else
                {
                    // Don't retry an image opener as a regular link.
                    literal.Append("![");
                    i += 2;
                }
                continue;
            }

            if (c == '[' && Link(text, i) is { } link)
            {
                Flush();
                runs.AddRange(Nest(link.Text, MarkdownStyle.None, new MarkdownLink(link.Url)));
                i = link.End;
                continue;
            }

            literal.Append(c);
            i++;
        }

        Flush();
        return runs;
    }

    private sealed record Bounds(int Start, int End);

    // Finds the closer for the marker at i. Content must be non-empty so bare
    // or doubled markers never swallow text; unclosed markers stay literal.
    private static Bounds? Match(string text, int i, string marker)
    {
        // A streamed reply can end partway through an opening marker.
        if (!text.AsSpan(i).StartsWith(marker, StringComparison.Ordinal)) return null;
        int open = i + marker.Length;
        int at = text.IndexOf(marker, open, StringComparison.Ordinal);
        return at > open ? new Bounds(at, at + marker.Length) : null;
    }

    private sealed record CodeBounds(string Text, int End);

    // Literal text (user prompts) with only backtick code spans recognized: no
    // escapes, emphasis or links, so everything outside a closed span on the
    // same line is kept verbatim. Null when the text holds no code span.
    internal static IReadOnlyList<MarkdownRun>? ParseCodeSpans(string text)
    {
        List<MarkdownRun>? runs = null;
        int literal = 0, i = 0;
        while ((i = text.IndexOf('`', i)) >= 0)
        {
            if (CodeSpan(text, i) is { } code && code.Text.Length != 0 && code.Text.Trim().Length != 0 &&
                text.AsSpan(i, code.End - i).IndexOfAny('\n', '\r') < 0)
            {
                runs ??= new();
                if (i > literal) runs.Add(new(text[literal..i]));
                runs.Add(new(code.Text, Code: true));
                i = literal = code.End;
            }
            else
            {
                // Skip the whole backtick run so a longer opener is not re-read as shorter ones.
                while (i < text.Length && text[i] == '`') i++;
            }
        }
        if (runs != null && literal < text.Length) runs.Add(new(text[literal..]));
        return runs;
    }

    private static CodeBounds? CodeSpan(string text, int i)
    {
        int n = 1;
        while (i + n < text.Length && text[i + n] == '`') n++;
        var marker = new string('`', n);
        int at = text.IndexOf(marker, i + n, StringComparison.Ordinal);
        if (at < 0) return null;
        var body = text[(i + n)..at];
        if (body.Length >= 2 && body.StartsWith(' ') && body.EndsWith(' ')) body = body[1..^1];
        return new(body, at + n);
    }

    private sealed record LinkSpan(string Text, string Url, int End);

    private static LinkSpan? Link(string text, int i, bool isImage = false)
    {
        int depth = 1, at = i + 1;
        while (at < text.Length && depth > 0)
        {
            if (text[at] == '\\') at += 2;
            else if (text[at] == '[') depth++;
            else if (text[at] == ']') depth--;
            else at++;
        }
        if (depth != 0 || at >= text.Length || text[at] != ']') return null;
        var label = text[(i + 1)..at];
        if (at + 1 >= text.Length || text[at + 1] != '(') return null;
        int start = at + 2, end = start, parens = 0;
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            if (text[end] == ')')
            {
                if (parens == 0) break;
                parens--;
            }
            // Image references keep their existing destination syntax.
            else if (!isImage && text[end] == '(') parens++;
            end++;
        }
        if (end == start || end == text.Length || parens != 0) return null;

        at = end;
        if (!isImage && char.IsWhiteSpace(text[at]))
        {
            while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
            if (at == text.Length || text[at] is not ('\'' or '"')) return null;
            var quote = text[at++];
            while (at < text.Length && text[at] != quote)
            {
                if (text[at] == '\\' && at + 1 < text.Length && (text[at + 1] == quote || text[at + 1] == '\\')) at++;
                at++;
            }
            if (at == text.Length) return null;
            at++;
            while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
        }
        if (at == text.Length || text[at] != ')') return null;
        return new LinkSpan(label, text[start..end], at + 1);
    }

    // Parses emphasized/link content, carrying the surrounding style and the
    // link target onto every nested run.
    private static IEnumerable<MarkdownRun> Nest(string text, MarkdownStyle style, MarkdownLink? link)
    {
        foreach (var run in ParseInlines(text))
            yield return run with
            {
                Style = run.Style | style,
                Link = run.Link || link != null,
                Url = run.Url ?? link?.Target,
                InteractiveLink = run.Image ? null : run.InteractiveLink ?? link,
            };
    }
}
