using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class ChatActivityTransportTests
{
    [Theory]
    [InlineData(1_710_000_000L, true)]
    [InlineData(0L, false)]
    [InlineData(-62_135_596_800L, false)]
    [InlineData(long.MaxValue, false)]
    public async Task ListAndGetDecodeLastTurnFromProtobufResponse(long lastTurn, bool known)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = await LoopbackAgent.StartAsync(timeout.Token, conversations:
        [
            new Wire.Conversation
            {
                Id = "dated", StartedAt = 1_700_000_000, LastTurnAt = lastTurn,
                RecapUpdatedAt = 1_720_000_000, TurnCount = 2
            }
        ]);
        using var session = await AgentSession.AttachAsync(server.Address, timeout.Token);
        var chat = Assert.Single(await session.ListAsync(timeout.Token));
        var read = await session.ReadChatAsync(chat.Id, timeout.Token);
        Assert.NotNull(read);
        DateTimeOffset? expected = known ? DateTimeOffset.FromUnixTimeSeconds(lastTurn) : null;
        Assert.Equal(expected, chat.LastActivity);
        Assert.Equal(expected, read.LastActivity);
        Assert.Equal(expected?.Offset, chat.LastActivity?.Offset);
        Assert.Equal(expected?.Offset, read.LastActivity?.Offset);
    }
}
