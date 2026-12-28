using System.Text;
using System.Text.Json;

namespace Cercano.Desktop;

// Expanded inline details only. Reflow separators, never deserialize values:
// duplicate keys, escape spellings, and number lexemes survive display and copy.
internal static class ToolDetailText
{
    internal sealed record Segment(string Text, string? Role = null);

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const string Punctuation = "Muted";

    internal static List<Segment>? Format(TranscriptRow row)
    {
        if (row.DetailArgs is not { } args) return null;
        var result = row.DetailResult ?? "";
        var formattedArgs = Json(args);
        var formattedResult = Json(result);
        if (formattedArgs == null && formattedResult == null) return null;

        var segments = formattedArgs ?? [new(args)];
        if (row.DetailIsError || result.Length > 0)
        {
            segments.Add(new(row.DetailIsError ? "\nError: " : "\n"));
            if (formattedResult != null) segments.AddRange(formattedResult);
            else segments.Add(new(result));
        }
        return segments;
    }

    private static List<Segment>? Json(string text)
    {
        var trimmed = text.AsSpan().TrimStart(" \t\n\r".AsSpan());
        if (trimmed.IsEmpty || trimmed[0] is not ('{' or '[')) return null;
        try
        {
            var bytes = StrictUtf8.GetBytes(text);
            var reader = new Utf8JsonReader(bytes);
            var segments = new List<Segment>();
            var previous = JsonTokenType.None;
            var depth = 0;
            while (reader.Read())
            {
                var token = reader.TokenType;
                bool opens = token is JsonTokenType.StartArray or JsonTokenType.StartObject;
                bool closes = token is JsonTokenType.EndArray or JsonTokenType.EndObject;
                bool afterOpen = previous is JsonTokenType.StartArray or JsonTokenType.StartObject;
                if (closes) depth--;
                if (previous == JsonTokenType.PropertyName)
                {
                    segments.Add(new(":", Punctuation));
                    segments.Add(new(" "));
                }
                else if (previous != JsonTokenType.None && !(afterOpen && closes))
                {
                    if (!afterOpen && !closes) segments.Add(new(",", Punctuation));
                    segments.Add(new("\n" + new string(' ', depth * 2)));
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
                segments.Add(new(StrictUtf8.GetString(bytes.AsSpan((int)reader.TokenStartIndex, length)), role));
                if (opens) depth++;
                previous = token;
            }
            return segments;
        }
        catch (Exception error) when (error is JsonException or EncoderFallbackException)
        {
            // Includes truncated JSON or JSON followed by non-JSON text. No partial styling.
            return null;
        }
    }
}
