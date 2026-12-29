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

// The command captures the rendered request, never a mutable 'current request' ID.
public sealed class ToolPrompt(string heading, string details, Func<ToolPrompt, bool, Task> decide)
{
    public string Heading => heading;
    public string Details => details;
    public string? PlanReason { get; private init; }
    public string? PlanEffort { get; private init; }
    public string? AdditionalArguments { get; private init; }
    public bool HasPlanSummary => PlanReason != null;
    public bool HasPlanEffort => PlanEffort != null;
    public bool HasDetails => Details.Length != 0;
    public bool HasAdditionalArguments => AdditionalArguments != null;
    public string AllowLabel => HasPlanSummary ? "Enter plan mode" : "Allow once";
    public Task AllowOnce() => decide(this, true);
    public Task Deny() => decide(this, false);

    internal static ToolPrompt FromRequest(Agent.PermissionRequired request, Func<ToolPrompt, bool, Task> decide)
    {
        var disclosure = request.Disclosure;
        var args = request.ArgsJson;
        var risk = request.Destructive ? "Destructive action · " : "";
        var heading = $"{risk}Allow {request.ToolName} once?";

        // Only the two known presentations can account for arguments. Free-form
        // disclosures from other tools are not evidence that a value is shown.
        if ((request.ToolName == "suggest_plan" && !request.Destructive) || request.ToolName == "plan_experiment")
        {
            try
            {
                using var doc = JsonDocument.Parse(args);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && ReadFields(doc.RootElement) is { } fields)
                {
                    if (request.ToolName == "suggest_plan" && StringField(fields, "reason") is { } reason)
                    {
                        var effort = StringField(fields, "effort");
                        if (!fields.ContainsKey("effort") || Matches(effort, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z"))
                            return new("Enter plan mode?", disclosure, decide)
                            {
                                PlanReason = reason, PlanEffort = effort,
                                AdditionalArguments = RemainingFields(fields, "reason", "effort")
                            };
                    }
                    else if (request.ToolName == "plan_experiment" && ExperimentArgumentsShown(fields, disclosure))
                        return new(heading, disclosure, decide)
                        {
                            AdditionalArguments = RemainingFields(fields, "package", "test")
                        };
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Includes escaped strings that cannot be decoded as Unicode.
                // Keep the wire text visible rather than using a partial summary.
            }
        }

        var details = string.IsNullOrEmpty(disclosure) ? args : string.IsNullOrEmpty(args) ? disclosure : disclosure + "\n" + args;
        return new(heading, details, decide);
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
        var value = field.Value.GetString();
        // Don't claim invisible/control characters or a possible truncation marker
        // are represented by the display text. The original JSON stays visible.
        return !string.IsNullOrWhiteSpace(value) && !value.TrimEnd().EndsWith('…') &&
            !value.EnumerateRunes().Any(r => System.Text.Rune.GetUnicodeCategory(r) is
                System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format)
            ? value : null;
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

    private static string? RemainingFields(Dictionary<string, JsonProperty> fields, string first, string second)
    {
        var extra = fields.Values.Where(f => !f.NameEquals(first) && !f.NameEquals(second)).ToArray();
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

    private void RequestPermission(string chat, ITurnSession sender, Agent.PermissionRequired request,
        TranscriptRows rows, CancellationToken token)
    {
        var tool = request.ToolUseId;
        var id = request.InputRequestId;
        if (Viewing || !OwnsTurn(chat, sender) || request.BackgroundTurn || !request.SupportsExactDecision ||
            sender is not IPromptSession session || string.IsNullOrWhiteSpace(tool) ||
            string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(request.ToolName)) return;
        // Capture the immutable value, not the mutable wire message. Never display or save it.
        var proof = request.DecisionProof;
        if (sender.PinnedConversation == null && proof.Length != 32)
        {
            rows.Append(new(Guid.NewGuid().ToString(), TranscriptKind.Warning,
                "This agent cannot verify the initiating client. Desktop approval is unavailable."));
            return;
        }
        prompts[chat] = new(ToolPrompt.FromRequest(request, Decide), sender, token);
        RefreshInputAttention();
        UpdateActions();
        Alerts?.Pending();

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
