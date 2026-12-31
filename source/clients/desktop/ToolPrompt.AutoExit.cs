using System.Text.Json;

namespace Cercano.Desktop;

// Native prompt for auto_exit: leaves autonomous mode and marks the run abandoned,
// never complete (builtins/autonomous.go). Allow/deny semantics are unchanged.
public sealed partial class ToolPrompt
{
    internal const string AutoExitTool = "auto_exit";

    private static ToolPrompt? ReadAutoExitReview(Dictionary<string, JsonProperty> fields,
        string disclosure, Func<ToolPrompt, bool, Task> decide)
    {
        List<ApprovalSection> sections = [];
        HashSet<string> represented = new(StringComparer.Ordinal);
        if (fields.TryGetValue("reason", out var field))
        {
            // Anything not faithfully renderable falls back to the raw request.
            if (!field.NameEquals("reason") || SafeText(field.Value, multiline: true) is not { } reason) return null;
            sections.Add(new("Reason", reason));
            represented.Add("reason");
        }

        if (!string.IsNullOrEmpty(disclosure)) sections.Add(new("Request disclosure", disclosure));
        return new("Leave autonomous mode?", "", decide)
        {
            Review = new("Leave autonomous mode", "Stay in autonomous mode", sections,
                "Leaving ends this autonomous run without marking it complete. Work done so far is kept. If you choose Stay in autonomous mode, the run continues."),
            AdditionalArguments = RemainingFields(fields, represented)
        };
    }
}
