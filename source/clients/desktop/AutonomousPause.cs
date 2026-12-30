using System.Text.Json;
using Grpc.Core;

namespace Cercano.Desktop;

/// <summary>Recognizes recorded autonomous blockers and run exits in one turn's ordered tool events.</summary>
internal sealed class AutonomyEvents
{
    internal const string BlockerTool = "report_autonomous_blocker";
    // The tool also succeeds without recording anything when it yields to a child budget
    // review, so success alone is not a pause. This is the start of its recorded result
    // (report_autonomous_blocker.go), within the agent's 80-character summary limit.
    private const string Recorded = "Autonomous run paused: blocker recorded";
    private readonly Dictionary<string, (string Name, string Args)> calls = new(StringComparer.Ordinal);

    internal enum Change { None, Paused, Ended }

    internal (Change Change, string ToolUseId, string Args) Observe(Agent.StreamProcessResponse message)
    {
        if (message.ToolUseStart is { } start && start.ToolName is BlockerTool or "auto_exit" or "request_autonomous_exit")
            calls[message.ToolUseStart.ToolUseId] = (message.ToolUseStart.ToolName, "");
        else if (message.ToolUseStop is { } stop && calls.TryGetValue(stop.ToolUseId, out var call))
            calls[stop.ToolUseId] = call with { Args = stop.ArgsSummary };
        else if (message.ToolExecComplete is { } done && calls.Remove(done.ToolUseId, out var finished) && !done.IsError)
        {
            if (finished.Name != BlockerTool) return (Change.Ended, "", "");
            if (done.Summary.StartsWith(Recorded, StringComparison.Ordinal)) return (Change.Paused, done.ToolUseId, finished.Args);
        }
        return (Change.None, "", "");
    }

    internal static string Reason(string? args)
    {
        try
        {
            using var document = JsonDocument.Parse(args ?? "");
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String
                ? reason.GetString()!.Trim() : "";
        }
        catch (JsonException) { return ""; }
    }
}

public sealed partial class WorkspaceViewModel
{
    internal const string AutonomousPauseHeading = "⚠  Autonomous run paused";
    private const string PauseNextStep = "Next step: Reply in this chat with what is needed. Your next message resumes the run.";

    private sealed class AutonomousPause(object sender, TranscriptRows rows, string reason)
    {
        public object Sender { get; } = sender;
        public string RowId { get; } = $"pause:{Guid.NewGuid():N}";
        public TranscriptRows Rows { get; set; } = rows; // where the block is currently shown
        public string Reason { get; set; } = reason;
        public string Text => $"{(Reason.Length == 0 ? "The agent needs your input. Open the tool call for the reason." : Reason)}\n\n{PauseNextStep}";
    }

    // Live pauses only, by chat. History never adds one: a saved call cannot show
    // whether its run has since resumed or ended.
    private readonly Dictionary<string, AutonomousPause> pauses = new(StringComparer.Ordinal);

    private bool IsPaused(string chat, AutonomousPause pause) => OwnsTurn(chat, pause.Sender) &&
        pause.Sender is not AgentSession { Closing.IsCancellationRequested: true };

    // Call after the message is applied to the transcript, so the block follows its tool row.
    private void ObserveAutonomy(string chat, ITurnSession service, TranscriptRows rows, AutonomyEvents events,
        Agent.StreamProcessResponse message)
    {
        var (change, tool, args) = events.Observe(message);
        if (change == AutonomyEvents.Change.Ended) EndPause(chat, "The autonomous run has ended.");
        if (change != AutonomyEvents.Change.Paused) return;
        // A second report in the same turn replaces the first, as it does on the agent.
        EndPause(chat, "Replaced by a newer request.");
        var pause = pauses[chat] = new(service, rows, AutonomyEvents.Reason(args));
        ShowPause(pause);
        RefreshInputAttention();
        // The stream shortens long arguments; the saved call has the whole reason.
        if ((pause.Reason.Length == 0 || pause.Reason.EndsWith('…')) && service is IToolDetailSession detail)
            _ = ReadFullReasonAsync(chat, tool, pause, detail);
    }

    private void EndPause(string chat, string outcome)
    {
        if (!pauses.Remove(chat, out var pause)) return;
        if (pause.Rows.Find(pause.RowId) is { } row)
        {
            row.Replace(pause.Text.Replace(PauseNextStep, outcome));
            pause.Rows.Refresh(row);
        }
        RefreshInputAttention();
    }

    private static void ShowPause(AutonomousPause pause)
    {
        if (pause.Rows.Find(pause.RowId) is { } row)
        {
            if (row.Text == pause.Text) return;
            row.Replace(pause.Text);
            pause.Rows.Refresh(row);
        }
        else pause.Rows.Append(new(pause.RowId, TranscriptKind.Error, pause.Text) { Heading = AutonomousPauseHeading });
    }

    // Reopening a paused chat reloads saved rows, which do not include the block.
    private void RestorePause()
    {
        if (selected is not { } chat || reading != null || lifetime.IsCancellationRequested ||
            !pauses.TryGetValue(chat.Id, out var pause) || !IsPaused(chat.Id, pause)) return;
        pause.Rows = Transcript;
        ShowPause(pause);
    }

    private async Task ReadFullReasonAsync(string chat, string tool, AutonomousPause pause, IToolDetailSession session)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (attempt != 0) await Task.Delay(TimeSpan.FromSeconds(attempt), lifetime);
                var saved = await session.ReadToolCallAsync(chat, tool, lifetime);
                if (!ReferenceEquals(pauses.GetValueOrDefault(chat), pause)) return;
                if (saved is not { ToolName: AutonomyEvents.BlockerTool, IsError: false } ||
                    AutonomyEvents.Reason(saved.ArgsJson) is not { Length: > 0 } reason) continue;
                pause.Reason = reason;
                ShowPause(pause);
                return;
            }
            catch (RpcException) { }
            catch (IOException) { }
            catch (Exception error) when (error is OperationCanceledException or InvalidOperationException) { return; }
        }
    }
}
