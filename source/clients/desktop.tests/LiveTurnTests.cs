using Xunit;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class LiveTurnTests
{
    private const string Selection = "CERCANO_TEST_DISPOSABLE_LOCAL_TURN";
    private sealed class LocalTurnFactAttribute : FactAttribute
    {
        public LocalTurnFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Selection)))
                Skip = "Requires a fresh disposable local-only development selection.";
        }
    }

    [LocalTurnFact]
    public async Task StreamAndResumeLocalReply()
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        using var session = await AgentSession.AttachPinnedAsync(Environment.GetEnvironmentVariable(Selection)!, token);
        try
        {
            var id = session.PinnedConversation!;
            var rows = new TranscriptRows();
            var output = new TurnOutput(rows);
            const string prompt = "Do not use tools. Reply with only the words: blue maple";
            var chunks = 0;
            await foreach (var message in session.SendAsync(id, prompt, token))
            {
                if (message.TokenDelta?.Content.Length > 0) chunks++;
                output.Apply(message);
            }
            output.Finish();
            Assert.True(output.Completed);
            Assert.True(chunks > 0);
            var reply = Assert.Single(Enumerable.Range(0, rows.Count).Select(i => rows[i]), r => r.Kind == TranscriptKind.Assistant);
            Assert.Contains("blue maple", reply.Text, StringComparison.OrdinalIgnoreCase);
            var saved = new List<Agent.PersistedTurn>();
            await foreach (var page in session.ReadHistoryAsync(id, token))
                saved.InsertRange(page.Prepend ? 0 : saved.Count, page.Turns);
            Assert.Contains(saved, t => t.Role == "user" && t.Content == prompt);
            Assert.Contains(saved, t => t.Role == "assistant" && t.Content == reply.Text);
        }
        finally
        {
            using var close = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await session.ReleaseAsync(close.Token);
        }
    }
}
