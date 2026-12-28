using Google.Protobuf;
using Grpc.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class TurnInterruptionTests
{
    private const string AbortDetail = "tool loop error: synthetic private detail";
    private const string Recovery = " Check saved messages before retrying. Nothing was resent.";

    [Fact]
    public async Task TransportDropAfterPartialReplyHasNoServerStatus()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var drop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = new LoopbackAgent.InputScript
        {
            DropTurnTransport = true,
            Turn = async (response, _, ct) =>
            {
                await LoopbackAgent.WriteMessageAsync(response, new Wire.StreamProcessResponse
                    { TokenDelta = new() { Content = "partial reply" } }, ct);
                await drop.Task.WaitAsync(ct);
            },
        };
        await using var agent = await LoopbackAgent.StartAsync(token, credentialsDisabled: true, inputs: script);
        using var channel = Grpc.Net.Client.GrpcChannel.ForAddress("http://" + agent.Address);
        using var call = new Wire.Agent.AgentClient(channel).StreamProcessRequest(new() { Input = "test" }, cancellationToken: token);
        Assert.True(await call.ResponseStream.MoveNext(token));
        Assert.Equal("partial reply", call.ResponseStream.Current.TokenDelta.Content);
        drop.SetResult();
        var error = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(token));
        Assert.Equal(StatusCode.Internal, error.StatusCode);
        Assert.IsType<System.Net.Http.HttpProtocolException>(error.Status.DebugException);
    }

    [Theory]
    [InlineData(StatusCode.Unknown, AbortDetail, "The server's tool loop ended with an error.")]
    [InlineData(StatusCode.Unavailable, "synthetic private detail", "Connection to the agent was interrupted.")]
    [InlineData(StatusCode.Internal, AbortDetail, "Reply interrupted.")]
    [InlineData(StatusCode.Unknown, "synthetic private detail: " + AbortDetail, "Reply interrupted.")]
    [InlineData(StatusCode.Cancelled, AbortDetail, "Reply interrupted.")]
    [InlineData(StatusCode.OK, "", "Reply interrupted.")]
    [InlineData(StatusCode.OK, "", "Connection to the agent was interrupted.", true)]
    public async Task InterruptedTurnRequiresHistoryAndDoesNotReplay(
        StatusCode code, string detail, string warning, bool dropTransport = false)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var script = new LoopbackAgent.InputScript()
        {
            TurnStatus = new(code, detail),
            DropTurnTransport = dropTransport,
            Turn = async (response, _, ct) =>
            {
                await LoopbackAgent.WriteMessageAsync(response, new Wire.StreamProcessResponse
                    { TokenDelta = new() { Content = "partial reply" } }, ct);
                await LoopbackAgent.WriteMessageAsync(response, new Wire.StreamProcessResponse
                {
                    PermissionRequired = new()
                    {
                        ToolUseId = "test-tool-use", ToolName = "test-tool", InputRequestId = "test-prompt",
                        SupportsExactDecision = true, DecisionProof = ByteString.CopyFrom(new byte[32])
                    }
                }, ct);
                await finish.Task.WaitAsync(ct);
            },
            Resume = () =>
            {
                reads++;
                return new() { Turns = { new Wire.PersistedTurn { Id = "saved", Role = "assistant", Content = "saved reply" } } };
            }
        };
        await using var agent = await LoopbackAgent.StartAsync(token, credentialsDisabled: true, inputs: script);
        using var session = await AgentSession.AttachAsync(agent.Address, token);
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, agent.Address, token);
        vm.Draft = "first prompt";
        var sent = vm.Submit();
        while (vm.CurrentPrompt == null) await Task.Delay(10, token);
        var stale = vm.CurrentPrompt!;
        vm.Draft = "queued prompt";
        await vm.Submit();
        finish.SetResult();
        await sent.WaitAsync(token);

        Assert.Null(vm.CurrentPrompt);
        await stale.AllowOnce();
        Assert.Empty(agent.Decisions);
        Assert.True(vm.CanCheckHistory);
        Assert.False(vm.CanSubmit);
        Assert.Equal(new[] { "queued prompt" }, vm.QueuedPrompts);
        var beforeCheck = Rows(vm).ToArray();
        Assert.Contains(beforeCheck, r => r.Text == "partial reply");
        Assert.Equal(warning + Recovery, Assert.Single(beforeCheck, r =>
            r.Kind == TranscriptKind.Warning && r.Text.EndsWith(Recovery, StringComparison.Ordinal)).Text);
        Assert.DoesNotContain(beforeCheck, r => r.Text.Contains("synthetic private detail", StringComparison.Ordinal));
        await vm.Submit();
        Assert.Equal("first prompt", Assert.Single(agent.OwnerSendRequests).Input);
        Assert.Equal(0, reads);

        await vm.CheckHistory();
        Assert.Equal(1, reads);
        Assert.False(vm.CanCheckHistory);
        Assert.True(vm.CanSubmit);
        Assert.Equal(new[] { "queued prompt" }, vm.QueuedPrompts);
        Assert.Contains(Rows(vm), r => r.Text == "saved reply");
        Assert.Single(agent.OwnerSendRequests);
        Assert.Empty(agent.Decisions);
    }

    private static IEnumerable<TranscriptRow> Rows(WorkspaceViewModel vm) =>
        Enumerable.Range(0, vm.Transcript.Count).Select(i => vm.Transcript[i]);
}
