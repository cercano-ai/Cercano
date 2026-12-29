using System.Globalization;
using Grpc.Core;

namespace Cercano.Desktop;

internal enum SlashAction { Existing, Help, Find, Settings, Model, Rename, NewChat, Chats, Quit, ContextMaintenance, Plan, Export, ExportTrajectory, Tools, Tool, RestartAgent, Unavailable, Unknown }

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
        ["mode"] = new(SlashAction.Settings, "General"),
        ["strict"] = new(SlashAction.Settings, "General"),
        ["permissive"] = new(SlashAction.Settings, "General"),
        ["bypass"] = new(SlashAction.Settings, "General"),
        ["model"] = new(SlashAction.Model),
        ["plan"] = new(SlashAction.Plan),
        ["export"] = new(SlashAction.Export),
        ["traj"] = new(SlashAction.ExportTrajectory),
        ["rename"] = new(SlashAction.Rename),
        ["clear"] = new(SlashAction.NewChat),
        ["history"] = new(SlashAction.Chats),
        ["resume"] = new(SlashAction.Chats),
        ["quit"] = new(SlashAction.Quit),
        ["exit"] = new(SlashAction.Quit),
        ["context-regen"] = new(SlashAction.ContextMaintenance),
        ["compact"] = new(SlashAction.ContextMaintenance),
        ["clear-compacted-context"] = new(SlashAction.ContextMaintenance),
        ["elide-context"] = new(SlashAction.ContextMaintenance),
        ["tools"] = new(SlashAction.Tools),
        ["tool"] = new(SlashAction.Tool),
        ["restart-agent"] = new(SlashAction.RestartAgent),
        ["bounce"] = new(SlashAction.RestartAgent)
    };

    // Terminal commands whose agent operations the desktop does not offer yet.
    private static readonly string[] Unavailable =
    [
        "auto", "escalate", "ultrathink"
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
    internal Action? OpenSetup { get; set; }
    internal Action? OpenChatSearch { get; set; }
    internal Action? OpenRename { get; set; }
    internal Action? OpenSessionModel { get; set; }
    internal Action<string>? OpenContextAction { get; set; } // argument = the command name
    internal Action? CloseWindow { get; set; }
    // The save picker returns the full target path or null when the user cancels.
    internal Func<string, Task<string?>>? PickExportTarget { get; set; } // argument = the suggested default file name
    private CancellationTokenSource? exportPicker;

    // The suggested names mirror the terminal defaults (source/clients/cli/internal/ui/
    // export_view.go:455 for /traj, model.go:5409 writeExport for /export); the picker's
    // own overwrite prompt is the only overwrite protection.
    private string ExportDefaultName(string chatId, bool trajectory) => trajectory
        ? $"cercano-trajectory-{Slug(chatId)}-{DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.zip"
        : $"cercano-context-{chatId[..Math.Min(8, chatId.Length)]}.json";

    private static string Slug(string chatId)
    {
        Span<char> parts = stackalloc char[Math.Min(chatId.Length, 48)];
        var used = 0;
        foreach (var c in chatId)
        {
            if (used == parts.Length) break;
            if (char.IsAsciiLetterOrDigit(c)) parts[used++] = char.ToLowerInvariant(c);
            else if (used > 0 && parts[used - 1] != '-') parts[used++] = '-';
        }
        return used == 0 ? "conversation" : parts[..used].Trim('-').ToString();
    }

    // Same gating as the session model picker: the export targets the owned,
    // idle, selected chat and the agent must offer the service.
    private bool CanExport =>
        exportPicker == null && !Viewing && MainVisible && !ChangingChat &&
        !lifetime.IsCancellationRequested && reading == null &&
        agent is IExportSession && Selected is { } chat && Owns(chat.Id) &&
        !active.ContainsKey(chat.Id) && !interrupted.Contains(chat.Id);

    private async Task ExportAsync(bool trajectory)
    {
        var selected = Selected;
        if (agent is not IExportSession service || PickExportTarget is not { } pick || selected == null) return;
        var suggested = ExportDefaultName(selected.Id, trajectory);
        var chatId = selected.Id;
        var target = await pick(suggested).ConfigureAwait(true);
        // The chat may have changed while the dialog was open: only the still
        // owned, still idle selected chat may receive the export.
        if (!IsExportChatCurrent(chatId, service)) return;
        var display = target == null ? suggested : Path.GetFileName(target);
        if (target == null)
        {
            Status = "Export not confirmed. Nothing was written.";
            return;
        }
        exportPicker = new CancellationTokenSource();
        var token = exportPicker.Token;
        Changed(nameof(CanExport));
        try
        {
            if (trajectory)
            {
                var frames = service.ExportTrajectoryAsync(selected.Id, target, overwrite: false, token);
                await foreach (var frame in frames.ConfigureAwait(true))
                    if (frame.PayloadCase == Agent.ExportTrajectoryEvent.PayloadOneofCase.Progress &&
                        frame.Progress.Message.Length > 0)
                        Status = $"Exporting trajectory: {frame.Progress.Message}";
            }
            else
            {
                await service.ExportContextAsync(selected.Id, token).ConfigureAwait(true);
            }
            Transcript.Append(new TranscriptRow(Guid.NewGuid().ToString(), TranscriptKind.Info,
                $"Saved {display}."));
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is RpcException or IOException or InvalidOperationException or ArgumentException
            or UnauthorizedAccessException or NotSupportedException)
        {
            // The agent may have written part of the bundle before failing. Do not
            // retry, do not delete what was written, and never echo its error text.
            Status = "Export not confirmed. Nothing was retried.";
        }
        finally
        {
            exportPicker.Dispose();
            exportPicker = null;
            Changed(nameof(CanExport));
        }
    }

    private bool IsExportChatCurrent(string chatId, IExportSession service) =>
        exportPicker == null && !Viewing && MainVisible && !ChangingChat &&
        !lifetime.IsCancellationRequested && reading == null &&
        ReferenceEquals(agent, service) && Selected is { } chat && chat.Id == chatId && Owns(chatId) &&
        !active.ContainsKey(chatId) && !interrupted.Contains(chatId);

    // True when the draft is a "/" command that the older branches in Send() do not own.
    private bool LocalCommand => SlashCommands.Parse(Draft) is { } command &&
        SlashCommands.Route(command.Name).Action != SlashAction.Existing;

    private bool restartingAgent;

    // The restart targets the agent process, not a chat: connected and
    // non-viewing is enough, like the terminal's dispatchShutdown.
    internal bool CanRestartAgent =>
        !restartingAgent && !Viewing && MainVisible && !ChangingChat &&
        !lifetime.IsCancellationRequested && reading == null &&
        agent is IRestartAgentSession;

    private async Task RestartAgentAsync(IRestartAgentSession session, string reason)
    {
        restartingAgent = true;
        Changed(nameof(CanRestartAgent));
        try
        {
            var outcome = await session.RestartAgentAsync(reason, lifetime).ConfigureAwait(true);
            // Only fixed statuses, mirroring shutdown_decision.go. The desktop
            // never launches a replacement itself: the agent relaunches the next
            // time the app connects, so the succeeded wording deviates from the
            // terminal.
            Status = outcome switch
            {
                RestartAgentOutcome.Succeeded => "shutdown complete; the agent restarts when you reopen the app.",
                RestartAgentOutcome.Rejected => "shutdown incomplete: request rejected; automatic replacement blocked.",
                RestartAgentOutcome.Incomplete => "shutdown accepted but incomplete; automatic replacement blocked.",
                _ => "shutdown incomplete: request failed; automatic replacement blocked."
            };
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException)
        {
            // Viewer sessions are refused before any RPC; a fixed status only.
            Status = "Read-only viewer.";
        }
        finally
        {
            restartingAgent = false;
            Changed(nameof(CanRestartAgent));
        }
    }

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
                else Status = "Not sent. The chat model can be changed only in your own chat after its messages load.";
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
            case SlashAction.Export:
                if (!CanExport) Status = "Not sent. Export needs your own idle chat.";
                else if (PickExportTarget is not { }) NotAvailableHere();
                else if (Selected is { } exportChat)
                {
                    Draft = "";
                    _ = ExportAsync(trajectory: false);
                }
                break;
            case SlashAction.ExportTrajectory:
                if (!CanExport) Status = "Not sent. Export needs your own idle chat.";
                else if (PickExportTarget is not { }) NotAvailableHere();
                else if (Selected is { } trajChat)
                {
                    Draft = "";
                    _ = ExportAsync(trajectory: true);
                }
                break;
            case SlashAction.Tools:
                // Same gating as the chat model command: the list is only read
                // from the owned, idle, selected chat.
                if (CanRunTool && agent is IToolListSession) { Draft = ""; _ = ListToolsAsync(); }
                else Status = "Not sent. Tools can be listed only in your own idle chat.";
                break;
            case SlashAction.Tool:
                if (!CanRunTool) Status = "Not sent. Tools can be invoked only in your own idle chat.";
                else if (agent is not IToolListSession) NotAvailableHere();
                else
                {
                    var toolTokens = args.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (toolTokens.Length == 0) Status = $"Not sent. {ToolRendering.Usage}";
                    else { Draft = ""; _ = InvokeToolAsync(toolTokens[0], toolTokens[1..]); }
                }
                break;
            case SlashAction.RestartAgent:
                // shutdown_decision.go parity: the request targets the agent
                // process, so it needs a connected session, not an idle chat.
                if (!CanRestartAgent) Status = "Not sent. Restart needs a connected agent session.";
                else if (agent is IRestartAgentSession restart)
                {
                    if (restart.Pinned)
                        // The exact fixed text of the terminal (source/clients/cli/internal/
                        // ui/shutdown_decision.go): the dev host must keep running.
                        Status = "Restart unavailable: generation-aware restart is not implemented. The exact host must remain running; runtime changes requiring shutdown were not saved.";
                    else
                    {
                        // The terminal joins the trailing text as the reason and
                        // defaults to "user-requested restart" (restart_agent.go).
                        var reason = args.Trim();
                        if (reason.Length == 0) reason = "user-requested restart";
                        Draft = "";
                        _ = RestartAgentAsync(restart, reason);
                    }
                }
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
