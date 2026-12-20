using Xunit;
using System.Runtime.CompilerServices;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class LiveViewerTests
{
    private const string Selection = "CERCANO_TEST_ACTIVE_TERMINAL";
    private sealed class ViewerFactAttribute : FactAttribute
    {
        public ViewerFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Selection)))
                Skip = "Requires a disposable terminal that replies with blue maple.";
        }
    }

    private sealed class OneReply(IReplyViewer live) : IReplyViewer
    {
        public bool Final { get; private set; }
        public Task<Agent.GetConversationTurnsResponse> Snapshot(CancellationToken token) =>
            throw new InvalidOperationException("Expected live observation, not a saved snapshot.");
        public async IAsyncEnumerable<Agent.StreamProcessResponse> Replies([EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var message in live.Replies(token))
            {
                yield return message;
                if (message.FinalResponse != null)
                {
                    Final = true;
                    yield break;
                }
            }
        }
    }

    [ViewerFact]
    public async Task FollowTerminalReply()
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        using var session = await AgentSession.AttachPinnedAsync(Environment.GetEnvironmentVariable(Selection)!, token, observe: true);
        var vm = new WorkspaceViewModel();
        var feed = new OneReply(session);
        await vm.WatchAsync(feed, token);
        Assert.True(feed.Final, vm.Status);
        Assert.Equal(1, vm.Transcript.Count);
        Assert.Contains("blue maple", vm.Transcript[0].Text, StringComparison.OrdinalIgnoreCase);
        Assert.False(vm.Transcript[0].IsStreaming);
        vm.Draft = "test";
        Assert.False(vm.CanSend);
        Assert.False(vm.CanStop);
    }
}
