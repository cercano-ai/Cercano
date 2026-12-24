namespace Cercano.Desktop;

internal enum SlashAction { Existing, Help, Find, Settings, Model, Rename, NewChat, Chats, Quit, ContextMaintenance, Plan, Unavailable, Unknown }

internal readonly record struct SlashRoute(SlashAction Action, string? Page = null);

internal static class SlashCommands
{
    // Mirrors the terminal's slash registry (source/clients/cli/internal/slash).
    private static readonly Dictionary<string, SlashRoute> Routes = new(StringComparer.Ordinal)
    {
        ["c"] = new(SlashAction.Existing),
        ["setup"] = new(SlashAction.Existing),
        ["context"] = new(SlashAction.Existing),
        ["cloud"] = new(SlashAction.Existing),
        ["config"] = new(SlashAction.Existing),
        ["debug"] = new(SlashAction.Existing),
        ["d"] = new(SlashAction.Existing),
        ["dev"] = new(SlashAction.Existing),
        ["help"] = new(SlashAction.Help),
        ["version"] = new(SlashAction.Help),
        ["search"] = new(SlashAction.Find),
        ["s"] = new(SlashAction.Settings),
        ["settings"] = new(SlashAction.Settings),
        ["theme"] = new(SlashAction.Settings, "Appearance"),
        ["color"] = new(SlashAction.Settings, "Appearance"),
        ["mcp"] = new(SlashAction.Settings, "MCP"),
        ["runtime"] = new(SlashAction.Settings, "Runtime"),
        ["m"] = new(SlashAction.Settings, "Local models"),
        ["locus"] = new(SlashAction.Settings, "Setup"),
        ["mode"] = new(SlashAction.Settings, "General"),
        ["strict"] = new(SlashAction.Settings, "General"),
        ["permissive"] = new(SlashAction.Settings, "General"),
        ["bypass"] = new(SlashAction.Settings, "General"),
        ["model"] = new(SlashAction.Model),
        ["plan"] = new(SlashAction.Plan),
        ["rename"] = new(SlashAction.Rename),
        ["clear"] = new(SlashAction.NewChat),
        ["history"] = new(SlashAction.Chats),
        ["resume"] = new(SlashAction.Chats),
        ["quit"] = new(SlashAction.Quit),
        ["exit"] = new(SlashAction.Quit),
        ["context-regen"] = new(SlashAction.ContextMaintenance),
        ["compact"] = new(SlashAction.ContextMaintenance),
        ["clear-compacted-context"] = new(SlashAction.ContextMaintenance),
        ["elide-context"] = new(SlashAction.ContextMaintenance)
    };

    // Terminal commands whose agent operations the desktop does not offer yet.
    private static readonly string[] Unavailable =
    [
        "auto", "tools", "tool", "export", "traj", "restart-agent", "bounce",
        "escalate", "ultrathink"
    ];

    internal static IReadOnlyCollection<string> Names { get; } =
        Routes.Keys.Concat(Unavailable).ToArray();

    internal static (string Name, string Args)? Parse(string? draft)
    {
        if (draft == null || !draft.TrimStart().StartsWith('/')) return null;
        var parts = draft.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        return (parts[0][1..].ToLowerInvariant(), parts.Length > 1 ? parts[1].Trim() : "");
    }

    internal static SlashRoute Route(string name) =>
        Routes.TryGetValue(name, out var route) ? route :
        Unavailable.Contains(name) ? new(SlashAction.Unavailable) : new(SlashAction.Unknown);

    internal static string? Suggest(string name)
    {
        if (name.Length == 0) return null;
        string? best = null;
        foreach (var candidate in Names)
            if (candidate.StartsWith(name, StringComparison.Ordinal) && (best == null ||
                candidate.Length < best.Length ||
                (candidate.Length == best.Length && string.CompareOrdinal(candidate, best) < 0)))
                best = candidate;
        return best;
    }
}

public sealed partial class WorkspaceViewModel
{
    internal Action? OpenHelp { get; set; }
    internal Action<string>? OpenFind { get; set; }          // argument = query text, may be ""
    internal Action<string?>? OpenSettingsPage { get; set; } // null = current page
    internal Action? OpenChatSearch { get; set; }
    internal Action? OpenRename { get; set; }
    internal Action? OpenSessionModel { get; set; }
    internal Action<string>? OpenContextAction { get; set; } // argument = the command name
    internal Action? CloseWindow { get; set; }

    // True when the draft is a "/" command that the older branches in Send() do not own.
    private bool LocalCommand => SlashCommands.Parse(Draft) is { } command &&
        SlashCommands.Route(command.Name).Action != SlashAction.Existing;

    private void NotAvailableHere() => Status = "Not sent. That command is not available here.";

    private async Task RunLocalCommand()
    {
        var (name, args) = SlashCommands.Parse(Draft)!.Value;
        if (HasThumbnails)
        {
            Status = "Not sent. Commands cannot have attachments.";
            return;
        }
        var route = SlashCommands.Route(name);
        switch (route.Action)
        {
            case SlashAction.Help:
                if (OpenHelp is { } help) { Draft = ""; help(); } else NotAvailableHere();
                break;
            case SlashAction.Find:
                if (OpenFind is { } find) { Draft = ""; find(args); } else NotAvailableHere();
                break;
            case SlashAction.Settings:
                if (OpenSettingsPage is { } page) { Draft = ""; page(route.Page); } else NotAvailableHere();
                break;
            case SlashAction.Chats:
                if (OpenChatSearch is { } chats) { Draft = ""; chats(); } else NotAvailableHere();
                break;
            case SlashAction.Quit:
                if (CloseWindow is { } close) { Draft = ""; close(); } else NotAvailableHere();
                break;
            case SlashAction.Model:
                if (CanPickSessionModel && OpenSessionModel is { } model) { Draft = ""; model(); }
                else Status = "Not sent. The chat model can be changed only in your own idle chat.";
                break;
            case SlashAction.Rename:
                if (Selected == null) { Status = "Not sent. Open a chat before you rename it."; break; }
                if (args.Length == 0)
                {
                    if (OpenRename is { } rename) { Draft = ""; rename(); } else NotAvailableHere();
                    break;
                }
                if (await RenameAsync(Selected, args)) Draft = "";
                break;
            case SlashAction.NewChat:
                Draft = "";
                await StartChat();
                break;
            case SlashAction.ContextMaintenance:
                if (!CanEditContext) Status = "Not sent. Context maintenance needs your own idle chat.";
                else if (OpenContextAction is { } open) { Draft = ""; open(name); }
                else NotAvailableHere();
                break;
            case SlashAction.Plan:
                // Mirrors plan.go: no argument enters "plan"; off/default/none/exit
                // leave the profile; anything else names the profile to select.
                var tokens = args.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var profile = tokens.Length == 0 ? "plan"
                    : tokens[0] is "off" or "default" or "none" or "exit" ? "default" : tokens[0];
                if (profile != "default" && (profile.Length > 40 ||
                    profile.Any(c => c is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_'))))
                {
                    Status = "Not sent. Check the profile name.";
                    break;
                }
                Draft = "";
                await SetProfileAsync(profile);
                break;
            case SlashAction.Unavailable:
                // The name comes from the fixed table, so it is safe to show.
                Status = $"Not sent. /{name} is not available in the desktop yet.";
                break;
            default:
                // Unknown commands can carry a secret or a path: never echo the typed name or arguments.
                var suggestion = SlashCommands.Suggest(name);
                Status = suggestion == null
                    ? "Not sent. Unknown command. Press F1 for Help."
                    : $"Not sent. Unknown command. Did you mean /{suggestion}? Press F1 for Help.";
                break;
        }
    }
}
