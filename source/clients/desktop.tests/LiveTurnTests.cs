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
        var session = await AgentSession.AttachPinnedAsync(Environment.GetEnvironmentVariable(Selection)!, token);
        try
        {
            var id = session.PinnedConversation!;
            var vm = new WorkspaceViewModel();
            await vm.LoadAsync(session, session.Address, token);
            await vm.HistoryLoaded;
            Assert.Equal(id, vm.Selected?.Id);
            const string prompt = "Do not use tools. Reply with only the words: blue maple";
            vm.Draft = prompt;
            Assert.True(vm.CanSend, vm.Status);
            var rows = vm.Transcript;
            await vm.Send();
            Assert.True(rows.TextUpdates > 0);
            var reply = Assert.Single(Enumerable.Range(0, rows.Count).Select(i => rows[i]), r => r.Kind == TranscriptKind.Assistant);
            Assert.Contains("blue maple", reply.Text, StringComparison.OrdinalIgnoreCase);
            session.Dispose();
            session = await AgentSession.AttachPinnedAsync(Environment.GetEnvironmentVariable(Selection)!, token);
            var saved = new List<Agent.PersistedTurn>();
            await foreach (var page in session.ReadHistoryAsync(id, token))
                saved.InsertRange(page.Prepend ? 0 : saved.Count, page.Turns);
            Assert.Equal(new[] { "user", "assistant" }, saved.Select(t => t.Role));
            Assert.Equal(prompt, saved[0].Content);
            Assert.Equal(reply.Text, saved[1].Content);
        }
        finally
        {
            using var close = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await session.ReleaseAsync(close.Token); } finally { session.Dispose(); }
        }
    }
}
