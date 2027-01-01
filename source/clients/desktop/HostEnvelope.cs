using System.Text.RegularExpressions;

namespace Cercano.Desktop;

/// <summary>
/// Host task-completion wakes (server task_completion.go claimCompletionBatch) are
/// model input persisted as host-authored "system" rows, sometimes appended to an
/// autonomy continuation after "\n\n". They are bookkeeping, never transcript cards.
/// Only host-authored rows are filtered; user text is never inspected.
/// </summary>
internal static partial class HostEnvelope
{
    // The envelope plus the fixed instruction paragraph (absent after review redaction), at the end of the text.
    [GeneratedRegex(@"(?:\A|\n\n)<host:task-completions>\n.*?\n</host:task-completions>[ \t]*(?:\nDelegated tasks have finished\.[^\n]*)?\s*\z",
        RegexOptions.Singleline)]
    private static partial Regex Wake();

    /// Host text with any trailing completion wake removed; null when nothing visible remains.
    internal static string? Visible(string text)
    {
        if (text == "<host:execute-approved-plan/>") return null; // a reader gets the marker without the plan
        var normalized = text.Replace("\r\n", "\n");
        var match = Wake().Match(normalized);
        if (!match.Success) return text;
        var rest = normalized[..match.Index].TrimEnd();
        return rest.Length == 0 ? null : rest;
    }

    internal static bool Hide(string text) => Visible(text) == null;
}
