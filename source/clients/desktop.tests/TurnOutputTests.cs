using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

public sealed class TurnOutputTests
{
    [Theory]
    [InlineData("Hello world")]
    [InlineData("Hello world!")]
    public void FinalDoesNotRepeatStreamedText(string final)
    {
        var rows = new TranscriptRows();
        var turn = new TurnOutput(rows);
        turn.Apply(Token("Hello"));
        var assistant = rows[0];
        turn.Apply(Token(" world"));
        Assert.Equal(1, rows.Count);
        Assert.Same(assistant, rows[0]);
        Assert.Equal("Hello world", assistant.Text);
        Assert.True(assistant.IsStreaming);
        Assert.False(turn.Completed);

        turn.Apply(Final(final));

        Assert.Equal(1, rows.Count);
        Assert.Equal(TranscriptKind.Assistant, assistant.Kind);
        Assert.Equal(final, assistant.Text);
        Assert.False(assistant.IsStreaming);
        Assert.True(turn.Completed);
    }

    [Fact]
    public void ToolBoundariesSplitTextAndParallelResultsUseToolIds()
    {
        var rows = new TranscriptRows();
        var turn = new TurnOutput(rows);
        turn.Apply(Token("Checking"));
        turn.Apply(Tool("a", "search"));
        turn.Apply(Tool("b", "read"));
        turn.Apply(new() { ToolExecStart = new() { ToolUseId = "a" } });
        turn.Apply(new() { ToolExecComplete = new() { ToolUseId = "b", Detail = "20 lines" } });
        turn.Apply(new() { ToolExecComplete = new() { ToolUseId = "a", IsError = true, Summary = "No access" } });
        Assert.False(rows[0].IsStreaming);
        Assert.False(turn.Completed);
        turn.Apply(Token("Done"));
        turn.Apply(Final("Done"));

        Assert.Collection(Snapshot(rows),
            row => Check(row, TranscriptKind.Assistant, "Checking"),
            row => Check(row, TranscriptKind.Tool, "search"),
            row => Check(row, TranscriptKind.Tool, "read: 20 lines"),
            row => Check(row, TranscriptKind.Assistant, "Done"));
        Assert.True(rows[1].DetailIsError);
        Assert.Equal("a", rows[1].ToolUseId);
        Assert.False(rows[2].DetailIsError);
        Assert.Equal([rows[1], rows[2]], rows.Display.Members(rows.Display[1]));
        Assert.Same(rows[1], rows.Display[2]);
    }

    [Fact]
    public void LateFailureStaysBeforeProseAndMissingStartStillShowsFailure()
    {
        var rows = new TranscriptRows();
        var turn = new TurnOutput(rows);
        turn.Apply(Tool("a", "read"));
        turn.Apply(Token("Intervening prose"));
        turn.Apply(Tool("b", "read"));
        turn.Apply(new() { ToolExecComplete = new() { ToolUseId = "a", IsError = true, Summary = "raw-a" } });
        turn.Apply(new() { ToolExecComplete = new() { ToolUseId = "b", Detail = "1 line" } });
        turn.Apply(new() { ToolExecComplete = new() { ToolUseId = "missing", IsError = true, Summary = "raw-b" } });
        turn.Finish();

        Assert.Same(rows[0], rows.Display[0]);
        Assert.True(rows[0].DetailIsError);
        Assert.Equal("read", rows[0].Text);
        Assert.Same(rows[1], rows.Display[1]);
        Assert.Equal([rows[2], rows[3]], rows.Display.Members(rows.Display[2]));
        Assert.Same(rows[3], rows.Display[3]);
        Assert.True(rows[3].DetailIsError);
        Assert.Equal("Tool", rows[3].Text);
        Assert.Equal("missing", rows[3].ToolUseId);
    }

    [Fact]
    public void AutonomousResponsesHaveIndependentCompletionAndText()
    {
        var rows = new TranscriptRows();
        var turn = new TurnOutput(rows);
        turn.Apply(Final("First"));
        Assert.True(turn.Completed);
        turn.Apply(new() { RouteSelected = new() { Model = "local" } });
        Assert.False(turn.Completed);
        turn.Apply(Final("Second", notice: "Answered locally", errors: "Validation failed"));
        Assert.True(turn.Completed);
        turn.Apply(new() { Progress = new() { Message = "Continuation paused" } });
        Assert.True(turn.Completed);
        turn.Apply(Token("First"));
        Assert.False(turn.Completed);
        turn.Apply(Final("First"));
        turn.Finish();
        Assert.True(turn.Completed);

        Assert.Collection(Snapshot(rows),
            row => Check(row, TranscriptKind.Assistant, "First"),
            row => Check(row, TranscriptKind.Assistant, "Second"),
            row => Check(row, TranscriptKind.Error, "Validation failed"),
            row => Check(row, TranscriptKind.Info, "Answered locally"),
            row => Check(row, TranscriptKind.Info, "Continuation paused"),
            row => Check(row, TranscriptKind.Assistant, "First"));
    }

    [Theory]
    [InlineData("Preamble", 2)]
    [InlineData("Final answer", 3)]
    public void FinalAfterToolCanRepeatPreambleOrSupplyAnswer(string final, int count)
    {
        var rows = new TranscriptRows();
        var turn = new TurnOutput(rows);
        turn.Apply(Token("Preamble"));
        turn.Apply(Tool("a", "read"));
        turn.Apply(Final(final));

        Assert.Equal(count, rows.Count);
        Assert.All(Snapshot(rows), row => Assert.False(row.IsStreaming));
        if (count == 3) Check(rows[2], TranscriptKind.Assistant, "Final answer");
    }

    [Fact]
    public void FinishSealsInterruptedResponseWithoutClaimingCompletion()
    {
        var rows = new TranscriptRows();
        var turn = new TurnOutput(rows);
        turn.Apply(Final("Prior answer"));
        turn.Apply(Tool("a", "search"));
        turn.Apply(Token("Partial"));
        Assert.True(rows[1].IsStreaming);
        Assert.True(rows[2].IsStreaming);
        turn.Finish();
        turn.Finish();

        Assert.False(turn.Completed);
        Assert.Equal(3, rows.Count);
        Check(rows[1], TranscriptKind.Tool, "search");
        Check(rows[2], TranscriptKind.Assistant, "Partial");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeReviewReplacesPendingCallButNotItsOutcome(bool failed)
    {
        const string name = "request_plan_approval";
        var rows = new TranscriptRows();
        var turn = new TurnOutput(rows);
        turn.Apply(Tool("approval", name));
        turn.Apply(Tool("other", "read"));
        var approval = rows[0];
        Assert.True(rows.Display[0].IsToolGroup);

        turn.Apply(new() { PermissionRequired = new() { ToolUseId = "approval", ToolName = name } }, nativeApproval: true);

        Assert.Equal(2, rows.Count);
        Assert.Equal(1, rows.Display.Count);
        Assert.Same(rows[1], rows.Display[0]);
        turn.Apply(new()
        {
            ToolExecComplete = new() { ToolUseId = "approval", IsError = failed, Summary = "Checkpoint result" }
        });

        Assert.False(approval.IsStreaming);
        Assert.Equal(failed, approval.DetailIsError);
        Assert.Equal(failed ? name : $"{name}: Checkpoint result", approval.Text);
        Assert.Equal([approval, rows[1]], rows.Display.Members(rows.Display[0]));
        if (failed) Assert.Same(approval, rows.Display[1]);
    }

    [Fact]
    public void PermissionAndAuthenticationProduceOnlyGenericWarnings()
    {
        var rows = new TranscriptRows();
        var turn = new TurnOutput(rows);
        turn.Apply(new()
        {
            PermissionRequired = new()
            {
                ToolName = "secret name", ArgsJson = "secret args", Disclosure = "secret disclosure"
            }
        });
        turn.Apply(new()
        {
            AuthenticationRequired = new()
            {
                Provider = "secret provider", Reason = "secret reason", ProfileName = "secret profile"
            }
        });
        turn.Apply(new() { AuthenticationRequired = new() { Resolved = true } });

        Assert.False(turn.Completed);
        Assert.Collection(Snapshot(rows),
            row => Check(row, TranscriptKind.Warning, "Tool permission is required. This client cannot respond to permission requests."),
            row => Check(row, TranscriptKind.Warning, "Authentication is required. This client cannot respond to authentication requests."));
    }

    private static Wire.StreamProcessResponse Token(string text) => new() { TokenDelta = new() { Content = text } };
    private static Wire.StreamProcessResponse Tool(string id, string name) =>
        new() { ToolUseStart = new() { ToolUseId = id, ToolName = name } };
    private static Wire.StreamProcessResponse Final(string text, string notice = "", string errors = "") =>
        new() { FinalResponse = new() { Output = text, Notice = notice, ValidationErrors = errors } };
    private static IEnumerable<TranscriptRow> Snapshot(TranscriptRows rows) =>
        Enumerable.Range(0, rows.Count).Select(i => rows[i]);
    private static void Check(TranscriptRow row, TranscriptKind kind, string text)
    {
        Assert.Equal(kind, row.Kind);
        Assert.Equal(text, row.Text);
        Assert.False(row.IsStreaming);
    }
}
