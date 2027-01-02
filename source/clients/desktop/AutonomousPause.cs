using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using Grpc.Core;

namespace Cercano.Desktop;

/// <summary>Recognizes recorded autonomous blockers and run exits in one turn's ordered tool events.</summary>
internal sealed partial class AutonomyEvents
{
    internal const string BlockerTool = "report_autonomous_blocker";
    private const string AskTool = "ask_user";
    // The tool also succeeds without recording anything when it yields to a child budget
    // review, so success alone is not a pause. This is the start of its recorded result
    // (report_autonomous_blocker.go), within the agent's 80-character summary limit.
    private const string Recorded = "Autonomous run paused: blocker recorded";
    private readonly Dictionary<string, (string Name, string Args)> calls = new(StringComparer.Ordinal);

    // The agent's ask_user result names the question it opened (input_request_sources.go). The
    // 80-character summary limit cuts the ID, but 50 of its 64 hash digits still identify it.
    [GeneratedRegex(@"\AQuestion recorded as (question-[0-9a-f]{50,64})(?:\u2026|\.)")]
    private static partial Regex Recording();

    /// IDs (or unique ID prefixes) of the questions the current agent turn asked. Each
    /// FinalResponse ends a turn, including the turns an autonomous run chains on one stream.
    internal List<string> Questions { get; private set; } = [];

    internal enum Change { None, Paused, Ended }

    internal (Change Change, string ToolUseId, string Args) Observe(Agent.StreamProcessResponse message)
    {
        if (message.FinalResponse != null) Questions = [];
        if (message.ToolUseStart is { ToolName: BlockerTool or AskTool or "auto_exit" or "request_autonomous_exit" })
            calls[message.ToolUseStart.ToolUseId] = (message.ToolUseStart.ToolName, "");
        else if (message.ToolUseStop is { } stop && calls.TryGetValue(stop.ToolUseId, out var call))
            calls[stop.ToolUseId] = call with { Args = stop.ArgsSummary };
        else if (message.ToolExecComplete is { } done && calls.Remove(done.ToolUseId, out var finished) && !done.IsError)
        {
            if (finished.Name == AskTool)
            {
                if (Recording().Match(done.Summary) is { Success: true } asked) Questions.Add(asked.Groups[1].Value);
                return (Change.None, "", "");
            }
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

/// <summary>A paused run and the question it asked, shown as one alert: question, reason, then status.</summary>
internal sealed record PauseAlert(string Question, string Reason, string Status)
{
    internal const string ReasonLabel = "Why it paused: ";
    internal string Text => Reason.Length == 0 ? $"{Question}\n\n{Status}" : $"{Question}\n\n{ReasonLabel}{Reason}\n\n{Status}";
}

public sealed partial class WorkspaceViewModel
{
    internal const string AutonomousPauseHeading = "⚠  Autonomous run paused";
    private const string PauseNextStep = "Next step: Reply in this chat with what is needed. Your next message resumes the run.";

    private const string PauseResumeHint = "Reply in this chat to resume the run.";

    private sealed class AutonomousPause(object sender, TranscriptRows rows, string reason, List<string> questions)
    {
        public object Sender { get; } = sender;
        public string RowId { get; } = $"pause:{Guid.NewGuid():N}";
        public TranscriptRows Rows { get; set; } = rows; // where the block is currently shown
        public string Reason { get; set; } = reason;
        public string? Outcome { get; set; } // set once the run is no longer paused here
        public List<string> Questions { get; } = questions; // asked by the turn that paused; grows until it ends
        public TranscriptRow? Question { get; private set; } // hidden while this block shows it
        public PauseAlert? Alert => Question is { } question ? new(question.Text, Reason, Outcome ?? PauseResumeHint) : null;
        public string Text => Alert?.Text ??
            $"{(Reason.Length == 0 ? "The agent needs your input. Open the tool call for the reason." : Reason)}\n\n{Outcome ?? PauseNextStep}";

        // The question keeps its own row and lifecycle; its changes redraw this block.
        public void Attach(TranscriptRow? question)
        {
            if (ReferenceEquals(Question, question)) return;
            if (Question is { } previous)
            {
                previous.PropertyChanged -= QuestionChanged;
                Rows.ShowIn(previous, null);
            }
            Question = question;
            if (question != null) question.PropertyChanged += QuestionChanged;
            ShowPause(this);
            if (question != null) Rows.ShowIn(question, Rows.Find(RowId));
        }

        private void QuestionChanged(object? sender, PropertyChangedEventArgs change) => ShowPause(this);
    }

    // Live pauses only, by chat. History never adds one: a saved call cannot show
    // whether its run has since resumed or ended.
    private readonly Dictionary<string, AutonomousPause> pauses = new(StringComparer.Ordinal);

    // Paused chats from the agent's chat list, including chats never opened here. They need
    // attention but have no block: the list carries no reason.
    private readonly HashSet<string> listedPauses = new(StringComparer.Ordinal);
    // Bumped when a reply, run exit or new blocker is seen here, so an older list can't revert it.
    private readonly Dictionary<string, long> pauseEdits = new(StringComparer.Ordinal);

    private Dictionary<string, long> PauseEdits() => new(pauseEdits, StringComparer.Ordinal);

    // edits: PauseEdits() from before the list was requested.
    private void ApplyListedPauses(IReadOnlyList<ChatSummary> listed, IReadOnlyDictionary<string, long> edits)
    {
        bool Unchanged(string id) => pauseEdits.GetValueOrDefault(id) == edits.GetValueOrDefault(id);
        listedPauses.RemoveWhere(Unchanged);
        listedPauses.UnionWith(listed.Where(c => c.Paused && Unchanged(c.Id)).Select(c => c.Id));
        EndMutesOfListedResumes(listed.Where(c => Unchanged(c.Id)));
        RefreshInputAttention();
    }

    // True when attention must be recomputed. Leaves this window's own pause block alone.
    private bool DropListedPause(string chat)
    {
        pauseEdits[chat] = pauseEdits.GetValueOrDefault(chat) + 1;
        return listedPauses.Remove(chat);
    }

    private bool IsPaused(string chat, AutonomousPause pause) => OwnsTurn(chat, pause.Sender) &&
        pause.Sender is not AgentSession { Closing.IsCancellationRequested: true };

    // Call after the message is applied to the transcript, so the block follows its tool row.
    private void ObserveAutonomy(string chat, ITurnSession service, TranscriptRows rows, AutonomyEvents events,
        Agent.StreamProcessResponse message)
    {
        var asked = events.Questions.Count;
        var (change, tool, args) = events.Observe(message);
        if (events.Questions.Count > asked) AttachQuestion(chat, rows);
        if (change == AutonomyEvents.Change.Ended) EndPause(chat, "The autonomous run has ended.", releaseQuestion: true);
        if (change != AutonomyEvents.Change.Paused) return;
        // A second report in the same turn replaces the first, as it does on the agent.
        EndPause(chat, "Replaced by a newer request.", releaseQuestion: true);
        var pause = pauses[chat] = new(service, rows, AutonomyEvents.Reason(args), events.Questions);
        ShowPause(pause);
        AttachQuestion(chat, rows);
        RefreshInputAttention();
        // The stream shortens long arguments; the saved call has the whole reason.
        if ((pause.Reason.Length == 0 || pause.Reason.EndsWith('…')) && service is IToolDetailSession detail)
            _ = ReadFullReasonAsync(chat, tool, pause, detail);
    }

    // Shows a pause and the question it is waiting on as one block. Only the exact question the
    // pausing turn asked qualifies; if that turn asked several, none can be singled out.
    private void AttachQuestion(string chat, TranscriptRows rows)
    {
        if (!pauses.TryGetValue(chat, out var pause) || !ReferenceEquals(pause.Rows, rows)) return;
        TranscriptRow? question = null;
        if (pause.Questions.Count == 1)
            for (int i = rows.Count - 1; i >= 0 && question == null; i--)
                if (rows[i].Id.StartsWith(QuestionRowPrefix + pause.Questions[0], StringComparison.Ordinal)) question = rows[i];
        // Withdrawn while the run is still paused: it is no longer what the run needs.
        if (question?.Text.EndsWith(QuestionClosed, StringComparison.Ordinal) == true) question = null;
        pause.Attach(question);
    }

    // releaseQuestion: the question outlives this block, so it goes back to its own row.
    private void EndPause(string chat, string outcome, bool releaseQuestion = false)
    {
        var listed = DropListedPause(chat);
        if (!pauses.Remove(chat, out var pause))
        {
            if (listed) RefreshInputAttention();
            return;
        }
        pause.Outcome = outcome;
        if (pause.Rows.Find(pause.RowId) != null)
        {
            if (releaseQuestion) pause.Attach(null);
            ShowPause(pause);
        }
        RefreshInputAttention();
    }

    private static void ShowPause(AutonomousPause pause)
    {
        if (pause.Rows.Find(pause.RowId) is { } row)
        {
            if (row.Text == pause.Text) return;
            row.Alert = pause.Alert;
            row.Replace(pause.Text);
            pause.Rows.Refresh(row);
        }
        else pause.Rows.Append(new(pause.RowId, TranscriptKind.Error, pause.Text)
            { Heading = AutonomousPauseHeading, Alert = pause.Alert });
    }

    // Reopening a paused chat reloads saved rows, which do not include the block.
    private void RestorePause()
    {
        if (selected is not { } chat || reading != null || lifetime.IsCancellationRequested ||
            !pauses.TryGetValue(chat.Id, out var pause) || !IsPaused(chat.Id, pause)) return;
        if (!ReferenceEquals(pause.Rows, Transcript))
        {
            pause.Attach(null); // the reloaded question is a new row
            pause.Rows = Transcript;
        }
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
