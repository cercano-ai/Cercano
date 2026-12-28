using System.Text.RegularExpressions;
using Segment = Cercano.Desktop.ToolDetailText.Segment;

namespace Cercano.Desktop;

// A small display lexer, not a parser. It produces text and theme roles only.
internal static class ToolSourceText
{
    internal static string ForPath(string? path) => path == null ? "" : Language(Path.GetExtension(path).TrimStart('.'));

    private static string Language(string name) => name.ToLowerInvariant() switch
    {
        "sh" or "bash" or "zsh" or "shell" => "shell",
        "py" or "python" or "rb" or "ruby" or "yaml" or "yml" or "toml" => "hash",
        "cs" or "csharp" or "go" or "js" or "javascript" or "jsx" or "mjs" or "ts" or "typescript" or "tsx"
            or "rs" or "rust" or "c" or "h" or "cpp" or "c++" or "cc" or "cxx" or "hpp" or "java" or "proto"
            or "protobuf" or "swift" or "kt" => "slash",
        "json" => "json",
        "md" or "markdown" => "markdown",
        "rkt" or "racket" or "scheme" => "scheme",
        "html" or "htm" or "xml" or "xaml" or "axaml" => "markup",
        "css" => "css",
        "sql" => "sql",
        "diff" or "patch" => "diff",
        _ => ""
    };

    private const string Block = @"/\*(?:[^*]|\*+[^*/])*\*+/";
    private const string Quoted = "\"(?:[^\"\\\\\r\n]|\\\\[^\r\n])*\"|'(?:[^'\\\\\r\n]|\\\\[^\r\n])*'";
    private const string Number = @"\b(?:0[xX][0-9a-fA-F]+|[0-9]+(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?)\b";
    private const string Word = @"\b[A-Za-z_][A-Za-z_0-9]*\b";
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "as", "async", "await", "break", "case", "catch", "class", "const", "continue", "def", "defer",
        "do", "done", "elif", "else", "end", "enum", "esac", "export", "fi", "finally", "fn", "for", "from",
        "func", "function", "if", "import", "in", "interface", "let", "match", "namespace", "new", "package",
        "private", "public", "raise", "return", "select", "struct", "switch", "then", "throw", "try", "type",
        "using", "var", "void", "while", "with", "yield", "where", "join", "insert", "update", "delete", "create"
    };
    private static Regex Lex(string comment, string extra = @"[^\s\w]") => new(
        $"(?<comment>{comment})|(?<string>{Quoted})|(?<number>{Number})|(?<word>{Word})|(?<symbol>{extra})",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
    private static readonly Regex Hash = Lex(@"\#[^\r\n]*");
    private static readonly Regex Slash = Lex(@"//[^\r\n]*|" + Block);
    private static readonly Regex Scheme = Lex(@";[^\r\n]*");
    private static readonly Regex Css = Lex(Block);
    private static readonly Regex Sql = Lex(@"--[^\r\n]*|" + Block);
    private static readonly Regex Json = Lex(@"\b\B");
    private static readonly Regex Markup = Lex(@"<!--[\s\S]*?-->", @"</?[A-Za-z][\w:.-]*|/?>");
    private static readonly Regex Shell = Lex(@"\#[^\r\n]*", @"\$\{[^}\r\n]*\}|\$[\w?]+|&&|\|\||>>|[|&;<>]");

    internal static List<Segment>? Source(string text, string language)
    {
        if (language == "diff") return Diff(text);
        var lexer = language switch
        {
            "shell" => Shell, "hash" => Hash, "slash" => Slash, "json" => Json,
            "markup" => Markup, "css" => Css, "sql" => Sql, "scheme" => Scheme, _ => null
        };
        if (lexer == null || text.Length > ToolDetailText.TextLimit) return null;
        var segments = new List<Segment>();
        int end = 0, lastMatchEnd = 0;
        bool command = true;
        for (var match = lexer.Match(text); match.Success; match = match.NextMatch())
        {
            var value = match.Value;
            if (language == "shell" && text.AsSpan(lastMatchEnd, match.Index - lastMatchEnd).Contains('\n')) command = true;
            lastMatchEnd = match.Index + match.Length;
            var role = match.Groups["comment"].Success ? "Muted" : match.Groups["string"].Success ? "InlineCode" :
                match.Groups["number"].Success ? "Gold" : match.Groups["symbol"].Success ? "Muted" :
                value is "true" or "false" or "null" or "True" or "False" or "None" ? "Success" :
                (language == "shell" && command) || Keywords.Contains(value) ? "Link" : null;
            if (language == "shell") command = value is "|" or "||" or "&&" or ";";
            if (role == null) continue;
            if (match.Index > end) segments.Add(new(text[end..match.Index]));
            segments.Add(new(value, role));
            if (segments.Count >= ToolDetailText.RunLimit) return null;
            end = match.Index + match.Length;
        }
        if (segments.Count == 0) return null;
        if (end < text.Length) segments.Add(new(text[end..]));
        return segments;
    }

    internal static List<Segment>? ChangedLines(string text, string prefix, string role)
    {
        var segments = new List<Segment>();
        foreach (var (start, end) in Lines(text))
        {
            if (segments.Count >= ToolDetailText.RunLimit) return null;
            segments.Add(new(prefix + text[start..end], role));
        }
        return segments;
    }

    internal static List<Segment>? Diff(string text)
    {
        // Don't mistake arbitrary +/− log lines for a patch. Require a hunk or
        // a recognizable Git/file header (binary and header-only patches exist).
        if (!text.Contains("@@ -", StringComparison.Ordinal) && !text.Contains("diff --git ", StringComparison.Ordinal)
            && !(text.Contains("--- ", StringComparison.Ordinal) && text.Contains("+++ ", StringComparison.Ordinal)))
            return null;
        var segments = new List<Segment>();
        int plain = 0;
        bool hunk = false, patch = false;
        foreach (var (start, end) in Lines(text))
        {
            var line = text.AsSpan(start, end - start);
            string? role = null;
            if (line.StartsWith("@@ -", StringComparison.Ordinal) && line[4..].Contains(" @@", StringComparison.Ordinal))
            {
                patch = hunk = true;
                role = "Link";
            }
            else if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                patch = true;
                hunk = false;
                role = "Link";
            }
            else if (!hunk && line.StartsWith("--- ", StringComparison.Ordinal) &&
                text.AsSpan(end).StartsWith("+++ ", StringComparison.Ordinal))
            {
                patch = true;
                role = "Muted";
            }
            else if (!hunk && patch && line.StartsWith("+++ ", StringComparison.Ordinal))
                role = "Muted";
            else if (hunk)
                role = line[0] switch { '+' => "Success", '-' => "Error", '\\' => "Muted", _ => null };
            if (role == null) continue;
            if (start > plain) segments.Add(new(text[plain..start]));
            segments.Add(new(text[start..end], role));
            if (segments.Count >= ToolDetailText.RunLimit) return null;
            plain = end;
        }
        if (segments.Count == 0) return null;
        if (plain < text.Length) segments.Add(new(text[plain..]));
        return segments;
    }

    internal static List<Segment>? Fences(string text)
    {
        if (!text.Contains("```", StringComparison.Ordinal) && !text.Contains("~~~", StringComparison.Ordinal)) return null;
        var segments = new List<Segment>();
        char marker = '\0';
        int width = 0, body = 0, plain = 0;
        string language = "";
        foreach (var (start, end) in Lines(text))
        {
            var line = text.AsSpan(start, end - start).Trim();
            if (line.Length < 3 || line[0] is not ('`' or '~')) continue;
            int count = 1;
            while (count < line.Length && line[count] == line[0]) count++;
            if (count < 3) continue;
            var info = line[count..].TrimStart();
            if (marker == '\0')
            {
                marker = line[0];
                width = count;
                body = end;
                var space = info.IndexOfAny(' ', '\t');
                language = Language((space < 0 ? info : info[..space]).ToString());
            }
            else if (line[0] == marker && count >= width && info.IsEmpty)
            {
                AppendBody(start);
                if (segments.Count >= ToolDetailText.RunLimit) return null;
                marker = '\0';
            }
        }
        // Preview can cut a fence short; the language is still explicit.
        if (marker != '\0') AppendBody(text.Length);
        if (segments.Count == 0 || segments.Count >= ToolDetailText.RunLimit) return null;
        if (plain < text.Length) segments.Add(new(text[plain..]));
        return segments;

        void AppendBody(int end)
        {
            if (language.Length == 0 || Source(text[body..end], language) is not { } code) return;
            if (body > plain) segments.Add(new(text[plain..body]));
            segments.AddRange(code);
            plain = end;
        }
    }

    private static IEnumerable<(int Start, int End)> Lines(string text)
    {
        for (int start = 0, end; start < text.Length; start = end)
        {
            var newline = text.IndexOf('\n', start);
            end = newline < 0 ? text.Length : newline + 1;
            yield return (start, end);
        }
    }
}
