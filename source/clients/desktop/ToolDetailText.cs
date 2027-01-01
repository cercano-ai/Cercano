using System.Text;
using System.Text.Json;

namespace Cercano.Desktop;

// Display-only projection shared by inline and preview. Generic JSON retains
// duplicate keys, escape spellings, and number lexemes.
internal static class ToolDetailText
{
    internal sealed record Segment(string Text, string? Role = null);

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const string Punctuation = "Muted";

    internal const int TextLimit = 64 * 1024;
    internal const int RunLimit = 2048;

    internal static List<Segment>? Format(TranscriptRow row)
    {
        var segments = row.DetailArgs is { } args
            ? Format(Name(row.DetailToolName, row),
                args, row.DetailResult ?? "", row.DetailIsError)
            : null;
        if (row.DetailNote is { } note) segments?.Add(new($"\n{note}", "Muted"));
        return segments;
    }

    internal static string Name(string? tool, TranscriptRow row) => string.IsNullOrWhiteSpace(tool)
        ? TranscriptPresentation.ToolName(row.SummaryText) : tool;

    internal static List<Segment>? Format(string tool, string args, string result, bool error)
    {
        tool = tool.Trim().ToLowerInvariant();
        var language = "";
        Func<string, Func<string, List<Segment>?>?>? field = null;
        bool shell = tool is "bash" or "shell" or "exec" or "runcommand" or "run_command" or "run_shell";
        if (args.Length <= TextLimit && tool is ("read" or "read_file" or "write" or "write_file" or
            "edit" or "edit_file"))
        {
            try
            {
                using var document = JsonDocument.Parse(args);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    bool HasString(string key) => root.TryGetProperty(key, out var value) &&
                        value.ValueKind == JsonValueKind.String;
                    var pathKey = HasString("path") ? "path" : HasString("file_path") ? "file_path" : null;
                    var path = pathKey != null ? root.GetProperty(pathKey).GetString() : null;
                    var pathLanguage = ToolSourceText.ForPath(path);
                    if (tool is "read" or "read_file") language = pathLanguage;
                    else if (!string.IsNullOrEmpty(path) && tool is ("write" or "write_file") && HasString("content"))
                        field = key => key == "content" ? text => SourceValue(text, pathLanguage) : null;
                    else if (!string.IsNullOrEmpty(path) && tool is ("edit" or "edit_file") &&
                        HasString("old_string") && HasString("new_string"))
                        field = key => key switch
                        {
                            "old_string" => text => ToolSourceText.ChangedLines(text, "- ", "Error"),
                            "new_string" => text => ToolSourceText.ChangedLines(text, "+ ", "Success"),
                            _ => null
                        };
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
            {
                // Malformed arguments have no reliable language or field hints.
            }
        }

        var formattedArgs = shell || field != null ? Json(args, field, shell) ?? Json(args) : Json(args);
        var formattedResult = result.Length > TextLimit ? null : Json(result) ??
            (error || language is "" or "json" or "markdown"
                ? ToolSourceText.Fences(result) ?? ToolSourceText.Diff(result)
                : ToolSourceText.Diff(result) ?? ToolSourceText.Source(result, language));
        if (formattedArgs == null && formattedResult == null) return null;

        var segments = formattedArgs ?? [new(args)];
        if (error || result.Length > 0)
        {
            segments.Add(new(error ? "\nError: " : "\n"));
            if (formattedResult != null) segments.AddRange(formattedResult);
            else segments.Add(new(result));
        }
        return segments;
    }

    // Keep the argument label and other metadata; display only the selected
    // field's actual, decoded text on its own lines (not a JSON quotation).
    private static List<Segment> SourceValue(string text, string language) =>
        ToolSourceText.Source(text, language) ?? [new(text)];

    private static void AddQuotedShell(List<Segment> segments, string raw, string decoded)
    {
        if (ToolSourceText.Source(decoded, "shell") is not { } source)
        {
            segments.Add(new(raw, "InlineCode"));
            return;
        }

        // The lexer spans decoded UTF-16 text. Walk the original JSON in step
        // with those spans so no escape is split, rewritten, or re-encoded.
        segments.Add(new("\"", "InlineCode"));
        int offset = 1;
        foreach (var part in source)
        {
            int start = offset;
            for (int i = 0; i < part.Text.Length; i++)
                offset += raw[offset] != '\\' ? 1 : raw[offset + 1] == 'u' ? 6 : 2;
            segments.Add(new(raw[start..offset], part.Role));
        }
        segments.Add(new("\"", "InlineCode"));
    }

    private static List<Segment>? Json(string text, Func<string, Func<string, List<Segment>?>?>? field = null,
        bool shell = false)
    {
        if (text.Length > TextLimit) return null;
        var trimmed = text.AsSpan().TrimStart(" \t\n\r".AsSpan());
        if (trimmed.IsEmpty || trimmed[0] is not ('{' or '[')) return null;
        try
        {
            var bytes = StrictUtf8.GetBytes(text);
            var reader = new Utf8JsonReader(bytes);
            var segments = new List<Segment>();
            var previous = JsonTokenType.None;
            var depth = 0;
            Func<string, List<Segment>?>? renderValue = null;
            bool afterSource = false, commandField = false;
            int argvIndex = -1;
            bool shellExecutable = false, scriptOption = false;
            while (reader.Read())
            {
                if (segments.Count >= RunLimit) return null;
                var token = reader.TokenType;
                bool opens = token is JsonTokenType.StartArray or JsonTokenType.StartObject;
                bool closes = token is JsonTokenType.EndArray or JsonTokenType.EndObject;
                bool afterOpen = previous is JsonTokenType.StartArray or JsonTokenType.StartObject;
                if (closes) depth--;
                bool commandValue = commandField && previous == JsonTokenType.PropertyName && depth == 1;
                string? commandText = commandValue && token == JsonTokenType.String ? reader.GetString() : null;
                bool multilineCommand = commandText != null && commandText.AsSpan().IndexOfAny('\r', '\n') >= 0;
                if (previous == JsonTokenType.PropertyName)
                {
                    segments.Add(new(":", Punctuation));
                    if (token == JsonTokenType.String && (multilineCommand || renderValue != null))
                    {
                        var source = multilineCommand ? SourceValue(commandText!, "shell") : renderValue!(reader.GetString()!);
                        if (source == null) return null;
                        if (source.Count > 0) segments.Add(new("\n"));
                        segments.AddRange(source);
                        afterSource = true;
                        previous = token;
                        continue;
                    }
                    segments.Add(new(" "));
                }
                else if (previous != JsonTokenType.None && !(afterOpen && closes))
                {
                    if (!afterOpen && !closes && !afterSource) segments.Add(new(",", Punctuation));
                    var newline = afterSource && segments[^1].Text.EndsWith('\n') ? "" : "\n";
                    segments.Add(new(newline + new string(' ', depth * 2)));
                    afterSource = false;
                }

                var role = token switch
                {
                    JsonTokenType.PropertyName => "Link",
                    JsonTokenType.String => "InlineCode",
                    JsonTokenType.Number => "Gold",
                    JsonTokenType.True or JsonTokenType.False or JsonTokenType.Null => "Success",
                    _ => Punctuation
                };
                // PropertyName's consumed bytes can include a colon and whitespace;
                // ValueSpan instead gives exactly the raw content inside the quotes.
                var length = token switch
                {
                    JsonTokenType.PropertyName or JsonTokenType.String => reader.ValueSpan.Length + 2,
                    _ when opens || closes => 1,
                    _ => reader.ValueSpan.Length
                };
                var raw = StrictUtf8.GetString(bytes.AsSpan((int)reader.TokenStartIndex, length));
                if (commandValue && token == JsonTokenType.StartArray)
                {
                    argvIndex = 0;
                    shellExecutable = scriptOption = false;
                }
                else if (token == JsonTokenType.EndArray && depth == 1)
                    argvIndex = -1;

                // Only inspect direct argv entries. Unlike a shell string, ordinary
                // argv entries never turn into operators, comments, or extra words.
                bool executable = false;
                if (argvIndex >= 0 && depth == 2 && !closes)
                {
                    if (argvIndex == 0 && token == JsonTokenType.String)
                    {
                        var name = reader.GetString()!;
                        executable = name.Length > 0;
                        shellExecutable = name[(name.LastIndexOf('/') + 1)..] is "sh" or "bash" or "zsh";
                    }
                    else if (argvIndex == 1 && shellExecutable && token == JsonTokenType.String)
                        scriptOption = reader.GetString() is "-c" or "-lc" or "-cl";
                    else if (argvIndex == 2 && scriptOption && token == JsonTokenType.String)
                        commandText = reader.GetString();
                    argvIndex++;
                }

                if (commandText != null) AddQuotedShell(segments, raw, commandText);
                else if (executable)
                {
                    segments.Add(new("\"", "InlineCode"));
                    segments.Add(new(raw[1..^1], "Link"));
                    segments.Add(new("\"", "InlineCode"));
                }
                else segments.Add(new(raw, role));
                if (token == JsonTokenType.PropertyName)
                {
                    if (field != null) renderValue = depth == 1 ? field(reader.GetString()!) : null;
                    if (shell && depth == 1)
                        commandField = reader.ValueTextEquals("command"u8) || reader.ValueTextEquals("cmd"u8);
                }
                if (opens) depth++;
                previous = token;
            }
            return segments.Count <= RunLimit ? segments : null;
        }
        catch (Exception error) when (error is JsonException or EncoderFallbackException or InvalidOperationException)
        {
            // Includes truncated JSON or JSON followed by non-JSON text. No partial styling.
            return null;
        }
    }
}
