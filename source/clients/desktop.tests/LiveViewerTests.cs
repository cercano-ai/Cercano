using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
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

    private sealed class OneReply(IReplyViewer live, ViewerRelay? relay) : IReplyViewer
    {
        public bool Final { get; private set; }
        public Task<Agent.GetConversationTurnsResponse> Snapshot(CancellationToken token) =>
            throw new InvalidOperationException("Expected live observation, not a saved snapshot.");
        public async IAsyncEnumerable<Agent.StreamProcessResponse> Replies([EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var message in live.Replies(token))
            {
                if (message.TokenDelta?.Content.Length > 0) relay?.DropFirst();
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
        var selection = Environment.GetEnvironmentVariable(Selection)!;
        using var relay = Environment.GetEnvironmentVariable("CERCANO_TEST_DROP_VIEWER") == "1"
            ? new ViewerRelay(selection, token) : null;
        using var session = await AgentSession.AttachPinnedAsync(relay?.SelectionPath ?? selection, token, observe: true);
        var vm = new WorkspaceViewModel();
        var feed = new OneReply(session, relay);
        await vm.WatchAsync(feed, token);
        Assert.True(feed.Final, vm.Status);
        Assert.Equal(1, vm.Transcript.Count);
        Assert.Equal("blue maple", vm.Transcript[0].Text.Trim(), ignoreCase: true);
        if (relay != null) Assert.True(relay.Reconnected);
        Assert.False(vm.Transcript[0].IsStreaming);
        vm.Draft = "test";
        Assert.False(vm.CanSend);
        Assert.False(vm.CanStop);
    }

    // Relay only the test viewer, never the initiating terminal. No payload logging.
    private sealed class ViewerRelay : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop;
        private TcpClient? first;
        private volatile bool reconnected;
        public bool Reconnected => reconnected;
        public string SelectionPath { get; }

        public ViewerRelay(string selection, CancellationToken token)
        {
            var data = JsonNode.Parse(File.ReadAllBytes(selection))!;
            var endpoint = IPEndPoint.Parse(data["Endpoint"]!.GetValue<string>());
            Assert.True(IPAddress.IsLoopback(endpoint.Address));
            stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            listener.Start();
            data["Endpoint"] = listener.LocalEndpoint.ToString();
            SelectionPath = Path.GetTempFileName();
            File.WriteAllText(SelectionPath, data.ToJsonString());
            _ = ForwardAsync(endpoint, stop.Token);
        }

        private async Task ForwardAsync(IPEndPoint endpoint, CancellationToken token)
        {
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    using var viewer = await listener.AcceptTcpClientAsync(token);
                    using var agent = new TcpClient(endpoint.AddressFamily);
                    await agent.ConnectAsync(endpoint, token);
                    var a = viewer.GetStream();
                    var b = agent.GetStream();
                    if (i == 0) Volatile.Write(ref first, viewer);
                    else reconnected = true;
                    var up = a.CopyToAsync(b, token);
                    var down = b.CopyToAsync(a, token);
                    await Task.WhenAny(up, down);
                    viewer.Dispose();
                    agent.Dispose();
                    try { await Task.WhenAll(up, down); }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
                }
            }
            catch (Exception) when (token.IsCancellationRequested) { }
        }

        public void DropFirst() => Interlocked.Exchange(ref first, null)?.Dispose();

        public void Dispose()
        {
            stop.Cancel();
            listener.Stop();
            stop.Dispose();
            File.Delete(SelectionPath);
        }
    }
}
