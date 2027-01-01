using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Cercano.Desktop;

/// Readable part of a request without a native review. Exact is set only when the
/// sections cover every argument; otherwise the raw request stays visible in Details.
public sealed record ApprovalSummary(string Tool, string? Notice, string? Warning,
    IReadOnlyList<ApprovalSection> Sections, string? Exact);

public sealed partial class ToolPrompt
{
    private const string ReviewExact = " Review the exact request below before deciding.";
    private const string Unreliable = "This request could not be summarized reliably." + ReviewExact;
    private const string EndsEarly = "This request is incomplete: its text ends early." + ReviewExact;

    public ApprovalSummary? Summary { get; private init; }

    // The disclosure text is a JSON object of the unrepresented top-level fields.
    public int AdditionalArgumentCount
    {
        get
        {
            if (AdditionalArguments == null) return 0;
            using var extra = JsonDocument.Parse(AdditionalArguments);
            return extra.RootElement.EnumerateObject().Count();
        }
    }
    public string AdditionalArgumentCountText => AdditionalArgumentCount == 1 ? "1 argument" : $"{AdditionalArgumentCount} arguments";
    public string ArgumentsClosedLabel => $"▸ Additional request arguments ({AdditionalArgumentCount})";
    public string ArgumentsOpenLabel => $"▾ Additional request arguments ({AdditionalArgumentCount})";

    private sealed record KnownField(string Name, string Label, bool Required = false, bool List = false, bool Multiline = false);

    private static readonly KnownField Reason = new("reason", "Reason", Multiline: true);
    private static readonly KnownField Goal = new("goal", "Goal", Required: true, Multiline: true);
    private static readonly KnownField Effort = new("effort", "Effort");
    private static readonly KnownField[] Paths = [new("spec_path", "Spec path"), new("plan_path", "Plan path")];
    private static readonly KnownField[] Brief =
    [
        new("done_when", "Completion criteria", List: true), new("constraints", "Constraints", List: true),
        new("review_points", "Review points", List: true)
    ];

    private static KnownField[]? KnownFields(string tool) => tool switch
    {
        "suggest_plan" => [Reason with { Required = true }, Effort],
        "request_plan_approval" =>
            [new("summary", "Summary", Required: true, Multiline: true), Effort with { Required = true }, .. Paths],
        "request_autonomous_execution" =>
            [new("summary", "Plan summary", Multiline: true), Effort, .. Paths, Reason, Goal, .. Brief],
        SuggestAutonomousTool =>
            [Reason, Goal, .. Brief, new("source_plan_path", "Source plan"), new("source_spec_path", "Source spec")],
        AutoExitTool => [Reason],
        _ => null
    };

    private static string ActionHeading(string tool)
    {
        var action = tool switch
        {
            "run_command" or "RunCommand" => "run a command",
            "write_file" or "Write" => "write a file",
            "edit_file" or "Edit" => "edit a file",
            "read_file" or "Read" => "read a file",
            "rm_file" => "delete a file",
            "git_add" => "stage files in Git",
            "git_commit" => "create a Git commit",
            "git_push" => "push to a Git remote",
            "git_reset_hard" => "reset the Git working tree and discard uncommitted changes",
            "github_issue_close" => "close a GitHub issue",
            "fetch" => "fetch a web page",
            "dispatch" or "workflow" => "start a background sub-agent",
            "plan_experiment" => "run a planning test",
            "suggest_plan" => "enter plan mode",
            "request_plan_approval" => "leave plan mode with this plan approved",
            "request_autonomous_execution" => "run the approved plan autonomously",
            SuggestAutonomousTool => "start autonomous mode",
            AutoExitTool => "leave autonomous mode",
            _ => null
        };
        if (action == null)
        {
            // Never present an external server's tool as the built-in action of the same name.
            var parts = tool.StartsWith("mcp__", StringComparison.Ordinal) ? tool[5..].Split("__", 2) : [];
            action = !Matches(tool, @"\A[A-Za-z0-9_.-]+\z") ? "use this tool"
                : parts is [{ Length: > 0 } server, { Length: > 0 } name] ? $"use “{Humanize(name)}” from the “{server}” server"
                : $"use “{Humanize(tool)}”";
        }
        return $"Allow Cercano to {action}?";
    }

    private static string Humanize(string name)
    {
        var words = name.Replace('_', ' ').Trim();
        return words.Length == 0 ? name : char.ToUpperInvariant(words[0]) + words[1..];
    }

    // Everything without a native review: a full summary where each argument can be
    // shown faithfully, otherwise the raw request with whatever is safe to summarize.
    private static ToolPrompt Summarize(Agent.PermissionRequired request, Func<ToolPrompt, bool, Task> decide)
    {
        var (tool, args, disclosure) = (request.ToolName, request.ArgsJson, request.Disclosure);
        var heading = (request.Destructive ? "Destructive action · " : "") + ActionHeading(tool);
        ToolPrompt Prompt(string details, string? notice, string? warning, IReadOnlyList<ApprovalSection> sections, string? exact) =>
            new(heading, details, decide)
            {
                Destructive = request.Destructive,
                Summary = new("Tool: " + tool, notice, string.IsNullOrEmpty(warning) ? null : warning, sections, exact)
            };

        var raw = string.IsNullOrEmpty(disclosure) ? args : string.IsNullOrEmpty(args) ? disclosure : disclosure + "\n" + args;
        if (args.Length == 0) return Prompt(raw, "No arguments were provided.", null, [], null);
        var known = KnownFields(tool);
        try
        {
            using var doc = ReadIntact(args, out var incomplete);
            if (doc == null || HasHiddenCharacters(args) || ReadFields(doc.RootElement) is not { } fields || tool == "plan_experiment")
                return Prompt(raw, incomplete ? EndsEarly : Unreliable, null, [], null);
            if (known != null)
            {
                var sections = ReadKnown(known, fields, out var issues);
                if (request.Destructive) issues.Insert(0, "it is marked destructive");
                var notice = incomplete ? EndsEarly
                    : issues.Count == 0 ? Unreliable
                    : $"This request has unexpected data: {string.Join("; ", issues)}." + ReviewExact;
                return Prompt(raw, notice, null, sections, null);
            }
            if (incomplete) return Prompt(raw, EndsEarly, null, [], null);
            return Prompt("", fields.Count == 0 ? "No arguments were provided." : null, disclosure, ReadGeneric(tool, fields), args);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return Prompt(raw, Unreliable, null, [], null);
        }
    }

    // Returns the object, or only its fully received fields if the text ends early.
    // Null means it is not an object or repeats a name; malformed text throws.
    private static JsonDocument? ReadIntact(string args, out bool incomplete)
    {
        incomplete = false;
        var bytes = Encoding.UTF8.GetBytes(args);
        var reader = new Utf8JsonReader(bytes, isFinalBlock: false, state: default);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var end = (int)reader.BytesConsumed;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 0)
                return JsonDocument.Parse(args); // Also rejects trailing text.
            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                // Includes a repeated name whose own value was cut off.
                if (reader.CurrentDepth == 1 && (reader.GetString()!.Any(c => !char.IsAscii(c)) || !names.Add(reader.GetString()!))) return null;
            }
            else if (reader.CurrentDepth == 1 && reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray))
                end = (int)reader.BytesConsumed;
        }
        incomplete = true;
        return JsonDocument.Parse(Encoding.UTF8.GetString(bytes, 0, end) + "}");
    }

    private static List<ApprovalSection> ReadKnown(KnownField[] known, Dictionary<string, JsonProperty> fields, out List<string> issues)
    {
        List<ApprovalSection> sections = [];
        issues = [];
        foreach (var spec in known)
        {
            if (!fields.TryGetValue(spec.Name, out var field))
            {
                if (spec.Required) issues.Add($"{spec.Name} is missing");
                continue;
            }
            var values = !field.NameEquals(spec.Name) ? null
                : spec.List ? ReadableList(field.Value)
                : Readable(field.Value) is { } text && !string.IsNullOrWhiteSpace(text) && (spec.Multiline || !text.Contains('\n')) ? [text] : null;
            if (values == null || values.Any(string.IsNullOrWhiteSpace))
            {
                issues.Add($"{spec.Name} is not in the expected format");
                continue;
            }
            var cut = values.Any(MayBeCut);
            if (cut) issues.Add($"{spec.Name} may be cut off");
            var label = spec.Label + (cut ? " (may be cut off)" : "");
            sections.Add(!spec.List ? new(label, values[0]) : values.Count == 0 ? new(label, "None specified.") : new(label, null, values));
        }
        var others = fields.Keys.Count(name => known.All(k => !k.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
        if (others != 0) issues.Add(others == 1 ? "1 other argument is not summarized" : $"{others} other arguments are not summarized");
        return sections;
    }

    private static List<ApprovalSection> ReadGeneric(string tool, Dictionary<string, JsonProperty> fields)
    {
        bool Argv(string name) => name == "cmd" && (tool is "run_command" or "RunCommand");
        string Label(string name) => Argv(name) ? "Command"
            : Matches(name, @"\A[A-Za-z0-9_.-]+\z") ? Humanize(name) : JsonSerializer.Serialize(name);
        // Two names must never share a label.
        var plain = fields.Keys.Select(Label).Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Count;

        List<(ApprovalSection Section, bool Long)> sections = [];
        foreach (var (name, field) in fields)
        {
            string text;
            IReadOnlyList<string>? bullets = null;
            var cut = false;
            if (field.Value.ValueKind == JsonValueKind.String && Readable(field.Value) is { Length: > 0 } value && value.Trim() is { Length: > 0 } trimmed &&
                (value.Contains('\n') || trimmed.Length == value.Length))
                (text, cut) = (value, MayBeCut(value));
            else if (field.Value.ValueKind == JsonValueKind.Array && ReadableList(field.Value) is { Count: > 0 } items &&
                (Argv(name) || items.All(i => i.Length != 0 && i.Trim().Length == i.Length)))
            {
                cut = items.Any(MayBeCut);
                text = Argv(name) ? string.Join(' ', items.Select(Quote)) : "";
                if (!Argv(name)) bullets = items;
            }
            else text = field.Value.GetRawText(); // Numbers, nested data and unusual text stay as sent.
            var label = (plain ? JsonSerializer.Serialize(name) : Label(name)) + (cut ? " (may be cut off)" : "");
            var size = bullets?.Sum(b => b.Length) ?? text.Length;
            sections.Add((new(label, bullets == null ? text : null, bullets),
                !Argv(name) && (size > 200 || text.Count(c => c == '\n') > 2)));
        }
        // File contents and similar go last so they cannot bury a path or flag.
        return sections.OrderBy(s => s.Long).Select(s => s.Section).ToList();
    }

    private static string Quote(string arg, int index) =>
        Matches(arg, index == 0 ? @"\A[A-Za-z0-9_@%+:,./-]+\z" : @"\A[A-Za-z0-9_@%+=:,./-]+\z")
            ? arg : "'" + arg.Replace("'", @"'\''") + "'";

    private static bool MayBeCut(string text) => text.TrimEnd().EndsWith('…');

    private static List<string>? ReadableList(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array) return null;
        List<string> items = [];
        foreach (var entry in value.EnumerateArray())
        {
            if (Readable(entry) is not { } text) return null;
            items.Add(text);
        }
        return items;
    }

    // Null when decoding would hide something the raw text shows.
    private static string? Readable(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return null;
        try { return value.GetString() is { } text && !HasHiddenCharacters(text) ? text : null; }
        catch (InvalidOperationException) { return null; } // Escapes that are not valid Unicode.
    }

    private static bool HasHiddenCharacters(string text) => text.Replace("\r\n", "\n").EnumerateRunes().Any(r =>
        r.Value is not ('\n' or '\t') && Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);
}
