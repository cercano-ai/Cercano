using Grpc.Core;
using Xunit;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class LiveCancellationTests
{
    private const string Selection = "CERCANO_TEST_CANCEL_SELECTION";
    private sealed class CancellationFactAttribute : FactAttribute
    {
        public CancellationFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Selection)))
                Skip = "Requires a disposable local-only selection.";
        }
    }

    [CancellationFact]
    public async Task CancelPinnedOwnerReplyAndReopenHistory()
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS"));
        var path = Environment.GetEnvironmentVariable(Selection)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        const string prompt = "Do not use tools. Write out the numbers 1 through 500, each on its own line.";
        string id;
        using (var owner = await AgentSession.AttachPinnedAsync(path, token))
        {
            id = owner.PinnedConversation!;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                var error = await Assert.ThrowsAsync<RpcException>(async () =>
                {
                    await foreach (var item in owner.SendAsync(id, prompt, stop.Token))
                    {
                        Assert.Null(item.FinalResponse);
                        if (item.TokenDelta?.Content.Length > 0) stop.Cancel();
                    }
                });
                Assert.True(stop.IsCancellationRequested);
                Assert.False(token.IsCancellationRequested);
                Assert.Equal(StatusCode.Cancelled, error.StatusCode);
            }
            catch
            {
                await owner.ReleaseAsync(token);
                throw;
            }
        }
        using var reopened = await AgentSession.AttachPinnedAsync(path, token);
        try
        {
            Assert.Equal(id, reopened.PinnedConversation);
            var users = new List<Agent.PersistedTurn>();
            await foreach (var page in reopened.ReadHistoryAsync(id, token))
                users.AddRange(page.Turns.Where(t => t.Role == "user"));
            Assert.Equal(prompt, Assert.Single(users).Content);
        }
        finally { await reopened.ReleaseAsync(token); }
    }
}
