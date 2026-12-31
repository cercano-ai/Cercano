using System.Text.Json;

namespace Cercano.Desktop;

// Native review for suggest_autonomous: the direct autonomous-entry gate. It
// mirrors the server schema (builtins/autonomous.go) and never implies a prior
// plan; source paths appear only when the request names them.
public sealed partial class ToolPrompt
{
    internal const string SuggestAutonomousTool = "suggest_autonomous";

    private static ToolPrompt? ReadSuggestAutonomousReview(Dictionary<string, JsonProperty> fields,
        string disclosure, Func<ToolPrompt, bool, Task> decide)
    {
        List<ApprovalSection> sections = [];
        HashSet<string> represented = new(StringComparer.Ordinal);
        bool Text(string name, string label, bool required = false, bool multiline = true)
        {
            if (!fields.TryGetValue(name, out var field)) return !required;
            if (!field.NameEquals(name) || SafeText(field.Value, multiline) is not { } text) return false;
            sections.Add(new(label, text));
            represented.Add(name);
            return true;
        }
        bool List(string name, string label)
        {
            if (!fields.TryGetValue(name, out var field)) return true;
            if (!field.NameEquals(name) || field.Value.ValueKind != JsonValueKind.Array) return false;
            List<string> bullets = [];
            foreach (var entry in field.Value.EnumerateArray())
            {
                if (SafeText(entry, multiline: true) is not { } text) return false;
                bullets.Add(text);
            }
            sections.Add(bullets.Count == 0 ? new(label, "None specified.") : new(label, null, bullets));
            represented.Add(name);
            return true;
        }

        // Anything not faithfully renderable falls back to the raw request.
        if (!Text("reason", "Reason") || !Text("goal", "Goal", required: true) ||
            !List("done_when", "Completion criteria") || !List("constraints", "Constraints") ||
            !List("review_points", "Review points") ||
            !Text("source_plan_path", "Source plan", multiline: false) ||
            !Text("source_spec_path", "Source spec", multiline: false))
            return null;

        if (!string.IsNullOrEmpty(disclosure)) sections.Add(new("Request disclosure", disclosure));
        return new("Start autonomous mode with this run brief?", "", decide)
        {
            Review = new("Start autonomous run", "Not now", sections,
                "Tool permissions still apply. If you choose Not now, autonomous mode does not start and this turn ends."),
            AdditionalArguments = RemainingFields(fields, represented),
            StartsRun = true
        };
    }
}
