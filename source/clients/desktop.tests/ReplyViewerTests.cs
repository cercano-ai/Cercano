using Grpc.Core;
using System.Runtime.CompilerServices;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class ReplyViewerTests
{
    private sealed class Feed(StatusCode? failure = null) : IReplyViewer
    {
        public int Reads;
        public async IAsyncEnumerable<Agent.StreamProcessResponse> Replies([EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            if (failure.HasValue) throw new RpcException(new Status(failure.Value, "private"));
            foreach (var (generation, seq, text) in new[] { (1,1,"Hi"),(1,1,"Hi"),(1,4,"!"),(2,1,"Next"),(1,5,"old") })
                yield return new() { TurnEpoch = "e", TurnGeneration = (ulong)generation, EventSequence = (ulong)seq, TokenDelta = new() { Content = text } };
        }
        public Task<Agent.GetConversationTurnsResponse> Snapshot(CancellationToken token)
        {
            Reads++;
            return Task.FromResult(new Agent.GetConversationTurnsResponse { Turns = { new Agent.ContextTurn { Role = "assistant", Kind = "text", Body = "Saved", Truncated = true } } });
        }
    }

    [Fact]
    public async Task OnlyFollowsUniqueReplies()
    {
        var vm = new WorkspaceViewModel();
        await vm.WatchAsync(new Feed(), default);
        Assert.Equal(2, vm.Transcript.Count);
        Assert.Equal("Hi!", vm.Transcript[0].Text);
        Assert.Equal("Next", vm.Transcript[1].Text);
        Assert.False(vm.Transcript[1].IsStreaming);
        Assert.True(vm.Viewing);
        vm.Draft = "test";
        Assert.False(vm.CanSend);
        Assert.False(vm.CanStop);
    }

    [Theory]
    [InlineData(StatusCode.PermissionDenied, 0)]
    [InlineData(StatusCode.Unavailable, 0)]
    [InlineData(StatusCode.Unimplemented, 1)]
    public async Task OnlyOlderAgentsUseSnapshot(StatusCode code, int reads)
    {
        var feed = new Feed(code);
        var vm = new WorkspaceViewModel();
        await vm.WatchAsync(feed, default);
        Assert.Equal(reads, feed.Reads);
        Assert.DoesNotContain("private", vm.Status);
        if (reads == 1) Assert.Contains("shortened", vm.Transcript[0].Text);
    }

    [Fact]
    public void RequiresExplicitSelection()
    {
        Assert.True(DesktopApp.ParseTarget(["--observe", "--dev-host=file"]).Observe);
        Assert.Throws<ArgumentException>(() => DesktopApp.ParseTarget(["--observe", "--address=localhost:1"]));
        Assert.Throws<ArgumentException>(() => DesktopApp.ParseTarget(["--observe=false", "--dev-host=file"]));
    }
}
