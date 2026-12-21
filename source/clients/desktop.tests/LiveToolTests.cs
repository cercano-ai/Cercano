using Xunit;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class LiveToolTests
{
    private const string Selection = "CERCANO_TEST_DISPOSABLE_TOOL_TURN";
    private sealed class ToolTurnFactAttribute : FactAttribute
    {
        public ToolTurnFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Selection)))
                Skip = "Requires a fresh disposable local-only development selection with read access to the test directory.";
        }
    }

    [ToolTurnFact]
    public async Task ReadFileAndResumeAnswer()
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var path = Path.Combine(AppContext.BaseDirectory, $"read-{Guid.NewGuid():N}.txt");
        var value = Guid.NewGuid().ToString("N")[..10];
        using var session = await AgentSession.AttachPinnedAsync(Environment.GetEnvironmentVariable(Selection)!, token);
        try
        {
            await File.WriteAllTextAsync(path, value, token);
            var vm = new WorkspaceViewModel();
            await vm.LoadAsync(session, session.Address, token);
            await vm.HistoryLoaded;
            Assert.Empty(Enumerable.Range(0, vm.Transcript.Count));
            vm.Draft = $"Use the Read tool once to read {path}. Do not use any other tools. Reply with only the file contents.";
            Assert.True(vm.CanSend, vm.Status);
            await vm.Send();
            var rows = Enumerable.Range(0, vm.Transcript.Count).Select(i => vm.Transcript[i]).ToList();
            Assert.Contains(rows, r => r.Kind == TranscriptKind.Tool && !r.IsStreaming && r.Text.Contains("read", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(rows, r => r.Kind == TranscriptKind.Assistant && !r.IsStreaming && r.Text.Contains(value));
            var saved = new List<Agent.PersistedTurn>();
            await foreach (var page in session.ReadHistoryAsync(session.PinnedConversation!, token))
                saved.InsertRange(page.Prepend ? 0 : saved.Count, page.Turns);
            Assert.Equal("assistant", saved[^1].Role);
            Assert.Contains(value, saved[^1].Content);
        }
        finally
        {
            File.Delete(path);
            using var close = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await session.ReleaseAsync(close.Token);
        }
    }
}
