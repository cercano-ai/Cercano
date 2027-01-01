using System.Text.Json;
using System.Text.RegularExpressions;
using Google.Protobuf;
using Grpc.Core;

namespace Cercano.Desktop;

public interface IPromptSession
{
    Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow, ByteString proof, CancellationToken token);
}

public sealed partial class AgentSession : IPromptSession
{
    public async Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow, ByteString proof, CancellationToken token)
    {
        if (viewer || (pin != null && pin.Conversation != chat))
            throw new InvalidOperationException("Not the initiating conversation.");
        ArgumentException.ThrowIfNullOrWhiteSpace(chat);
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        if (pin == null && proof.Length != 32)
            throw new InvalidOperationException("Missing initiating stream proof.");
        var result = await client.DecideToolPromptAsync(new()
        {
            ConversationId = chat, ToolUseId = tool, InputRequestId = prompt, Allow = allow, DecisionProof = proof
        }, deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: token);
        return result.Ok;
    }
}

public sealed record ApprovalSection(string Label, string? Text, IReadOnlyList<string>? Bullets = null);
public sealed record ApprovalReview(string Approve, string Decline, IReadOnlyList<ApprovalSection> Sections, string Consequences);

// The command captures the rendered request, never a mutable 'current request' ID.
public sealed partial class ToolPrompt(string heading, string details, Func<ToolPrompt, bool, Task> decide)
{
    public string Heading => heading;
    public string Details => details;
    public string? PlanReason { get; private init; }
    public string? PlanEffort { get; private init; }
    public string? AdditionalArguments { get; private init; }
    public ApprovalReview? Review { get; private init; }
    public bool HasReview => Review != null;
    // Only the autonomous review's approve action starts a run (and shows the play glyph).
    public bool StartsRun { get; private init; }
    public string DenyLabel => Review?.Decline ?? "Deny";
    public bool HasPlanSummary => PlanReason != null;
    // Every approval row uses the shared action styles; allowing a destructive request is red.
    public bool Destructive { get; private init; }
    public bool HasPlanEffort => PlanEffort != null;
    public bool HasDetails => Details.Length != 0;
    public bool ShowLegacyAdditionalArguments => !HasReview && AdditionalArguments != null;
    public string AllowLabel => Review?.Approve ?? (HasPlanSummary ? "Enter plan mode" : "Allow once");
    public Task AllowOnce() => decide(this, true);
    public Task Deny() => decide(this, false);

    internal static ToolPrompt FromRequest(Agent.PermissionRequired request, Func<ToolPrompt, bool, Task> decide)
    {
        var disclosure = request.Disclosure;
        var args = request.ArgsJson;
        var risk = request.Destructive ? "Destructive action · " : "";
        var heading = risk + ActionHeading(request.ToolName);

        // Free-form disclosures are not evidence that an argument is shown.
        var review = request.ToolName is "request_plan_approval" or "request_autonomous_execution" or SuggestAutonomousTool or AutoExitTool;
        if ((!request.Destructive && (review || request.ToolName == "suggest_plan")) || request.ToolName == "plan_experiment")
        {
            try
            {
                using var doc = JsonDocument.Parse(args);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && ReadFields(doc.RootElement) is { } fields)
                {
                    if (request.ToolName == SuggestAutonomousTool)
                    {
                        if (ReadSuggestAutonomousReview(fields, disclosure, decide) is { } brief) return brief;
                    }
                    else if (request.ToolName == AutoExitTool)
                    {
                        if (ReadAutoExitReview(fields, disclosure, decide) is { } exit) return exit;
                    }
                    else if (review && ReadApprovalReview(request.ToolName == "request_plan_approval", fields, disclosure, decide) is { } native)
                        return native;
                    if (request.ToolName == "suggest_plan" && StringField(fields, "reason") is { } reason)
                    {
                        var effort = StringField(fields, "effort");
                        if (!fields.ContainsKey("effort") || Matches(effort, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z"))
                            return new("Enter plan mode?", disclosure, decide)
                            {
                                PlanReason = reason, PlanEffort = effort,
                                AdditionalArguments = RemainingFields(fields, ["reason", "effort"])
                            };
                    }
                    else if (request.ToolName == "plan_experiment" && ExperimentArgumentsShown(fields, disclosure))
                        return new(heading, disclosure, decide)
                        {
                            Destructive = request.Destructive,
                            Summary = new("Tool: " + request.ToolName, null, null, [], null),
                            AdditionalArguments = RemainingFields(fields, ["package", "test"])
                        };
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Includes escaped strings that cannot be decoded as Unicode.
                // Keep the wire text visible rather than using a partial summary.
            }
        }

        return Summarize(request, decide);
    }

    private static Dictionary<string, JsonProperty>? ReadFields(JsonElement obj)
    {
        var fields = new Dictionary<string, JsonProperty>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in obj.EnumerateObject())
        {
            // The server's Go decoder can match case-folded field names. Treat
            // aliases, duplicates and non-ASCII names as ambiguous, never extras.
            if (field.Name.Any(c => !char.IsAscii(c)) || !fields.TryAdd(field.Name, field)) return null;
        }
        return fields;
    }

    private static string? StringField(Dictionary<string, JsonProperty> fields, string name)
    {
        if (!fields.TryGetValue(name, out var field) || !field.NameEquals(name) || field.Value.ValueKind != JsonValueKind.String)
            return null;
        return SafeText(field.Value);
    }

    private static string? SafeText(JsonElement element, bool multiline = false)
    {
        if (element.ValueKind != JsonValueKind.String) return null;
        var value = element.GetString();
        // Keep the raw arguments if a value cannot be rendered faithfully.
        return !string.IsNullOrWhiteSpace(value) && !value.TrimEnd().EndsWith('…') &&
            !value.EnumerateRunes().Any(r => !(multiline && r.Value == '\n') &&
                System.Text.Rune.GetUnicodeCategory(r) is
                    System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format)
            ? value : null;
    }

    private static ToolPrompt? ReadApprovalReview(bool plan, Dictionary<string, JsonProperty> fields,
        string disclosure, Func<ToolPrompt, bool, Task> decide)
    {
        List<ApprovalSection> sections = [];
        HashSet<string> represented = new(StringComparer.Ordinal);
        string? effort = null;
        bool Text(string name, string label, bool required = false, bool multiline = false, string? absent = null)
        {
            if (!fields.TryGetValue(name, out var field))
            {
                if (absent != null) sections.Add(new(label, absent));
                return !required;
            }
            if (!field.NameEquals(name) || SafeText(field.Value, multiline) is not { } text) return false;
            sections.Add(new(label, text));
            represented.Add(name);
            if (name == "effort") effort = text;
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
        string? DefaultPath(string name)
        {
            if (!plan) return null;
            var dir = effort!.Trim();
            if (dir.StartsWith("./", StringComparison.Ordinal)) dir = dir[2..];
            if (!dir.StartsWith("efforts/", StringComparison.Ordinal)) dir = "efforts/" + dir;
            // Show the usual default path without guessing how the host resolves unusual paths.
            return Matches(dir, @"\Aefforts/(?:[a-zA-Z0-9_-]+/)*[a-zA-Z0-9_-]+/?\z")
                ? $"{dir.TrimEnd('/')}/{name} (default)" : $"{name} in the declared effort (default)";
        }

        if (!Text("summary", plan ? "Summary" : "Plan summary", required: plan, multiline: true) ||
            !Text("effort", "Effort", required: plan) ||
            !Text("spec_path", "Spec path", absent: DefaultPath("spec.md")) ||
            !Text("plan_path", "Plan path", absent: DefaultPath("plan.md")) ||
            (!plan && (!Text("reason", "Reason", multiline: true) || !Text("goal", "Goal", required: true, multiline: true) ||
                !List("done_when", "Completion criteria") || !List("constraints", "Constraints") || !List("review_points", "Review points"))))
            return null;

        if (!string.IsNullOrEmpty(disclosure)) sections.Add(new("Request disclosure", disclosure));
        return new(plan ? "Approve this plan and leave plan mode?" : "Run the approved plan autonomously?", "", decide)
        {
            Review = plan
                ? new("Approve plan", "Keep planning", sections,
                    "In Git, approval commits only the spec and plan on the current branch. If the commit fails, you stay in plan mode. Outside Git, no commit is made.")
                : new("Start autonomous run", "Not now", sections,
                    "Tool permissions still apply. If you choose Not now, the plan stays approved and this turn ends."),
            AdditionalArguments = RemainingFields(fields, represented),
            StartsRun = !plan
        };
    }

    private static bool Matches(string? value, string pattern) =>
        value != null && Regex.IsMatch(value, pattern, RegexOptions.NonBacktracking);

    private static bool ExperimentArgumentsShown(Dictionary<string, JsonProperty> fields, string disclosure)
    {
        var package = StringField(fields, "package");
        var test = StringField(fields, "test");
        if (!Matches(package, @"\A(?:\.|\./[A-Za-z0-9_-]+(?:/[A-Za-z0-9_-]+)*)\z") ||
            !Matches(test, @"\ATest[A-Za-z0-9_]+\z")) return false;

        // Match the canonical server disclosure's actual argv, not substrings
        // that could appear in the warning, directory or an unrelated command.
        const string prefix = "Command argv: ";
        var lines = disclosure.Split('\n').Where(l => l.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        return lines.Length == 1 && JsonSerializer.Deserialize<string[]>(lines[0][prefix.Length..]) is { } argv &&
            argv.SequenceEqual(["go", "test", "-count=1", "-timeout=60s", "-run=^" + test + "$", package]);
    }

    private static string? RemainingFields(Dictionary<string, JsonProperty> fields, IReadOnlyCollection<string> represented)
    {
        var extra = fields.Values.Where(f => !represented.Contains(f.Name)).ToArray();
        // Keep raw property text (including nested values, escapes and duplicate
        // names inside those values); don't round-trip via a dictionary serializer.
        return extra.Length == 0 ? null : "{\n  " + string.Join(",\n  ", extra) + "\n}";
    }
}

public sealed partial class WorkspaceViewModel
{
    private sealed record PendingApproval(ToolPrompt Prompt, ITurnSession Sender, CancellationToken Stop);
    private readonly Dictionary<string, PendingApproval> prompts = new();
    public ToolPrompt? CurrentPrompt => !MainVisible || selected == null ? null : prompts.GetValueOrDefault(selected.Id)?.Prompt;

    private bool RequestPermission(string chat, ITurnSession sender, Agent.PermissionRequired request,
        TranscriptRows rows, CancellationToken token)
    {
        var tool = request.ToolUseId;
        var id = request.InputRequestId;
        if (Viewing || !OwnsTurn(chat, sender) || request.BackgroundTurn || !request.SupportsExactDecision ||
            sender is not IPromptSession session || string.IsNullOrWhiteSpace(tool) ||
            string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(request.ToolName)) return false;
        // Capture the immutable value, not the mutable wire message. Never display or save it.
        var proof = request.DecisionProof;
        if (sender.PinnedConversation == null && proof.Length != 32)
        {
            rows.Append(new(Guid.NewGuid().ToString(), TranscriptKind.Warning,
                "This agent cannot verify the initiating client. Desktop approval is unavailable."));
            return false;
        }
        var approval = ToolPrompt.FromRequest(request, Decide);
        if (approval.HasReview && sender is INewChatSession starter &&
            NewChatOffer.From(request, sender.PinnedConversation == chat) is { } offer)
        {
            var saved = request.Clone();
            approval.OfferNewChat(offer, shown => StartNewChat(shown, offer, chat, tool, id, proof, sender, starter, token, () =>
            {
                // Only while the same turn is still waiting on this request.
                if (token.IsCancellationRequested || prompts.ContainsKey(chat) || !OwnsTurn(chat, sender) ||
                    active.GetValueOrDefault(chat) is not { } reply || reply.Stop.Token != token) return;
                prompts[chat] = new(ToolPrompt.FromRequest(saved, Decide), sender, token);
                RefreshInputAttention();
                UpdateActions();
            }));
        }
        prompts[chat] = new(approval, sender, token);
        RefreshInputAttention();
        UpdateActions();
        Alerts?.Pending();
        return approval.HasReview;

        async Task Decide(ToolPrompt shown, bool allow)
        {
            if (Viewing || !ReferenceEquals(sender, agent) || !ReferenceEquals(CurrentPrompt, shown) ||
                token.IsCancellationRequested || !Owns(chat)) return;
            prompts.Remove(chat);
            RefreshInputAttention();
            UpdateActions();
            string outcome;
            try
            {
                var ok = await session.DecideAsync(chat, tool, id, allow, proof, token);
                outcome = ok ? (allow ? "Allowed once." : "Denied.") : "This request is no longer pending.";
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.FailedPrecondition)
            {
                outcome = "This request is no longer pending.";
            }
            catch (Exception ex) when (ex is RpcException or OperationCanceledException or IOException or InvalidOperationException)
            {
                outcome = "Decision not confirmed. It was not sent again.";
            }
            rows.Append(new(Guid.NewGuid().ToString(), TranscriptKind.Info, outcome));
        }
    }
}
