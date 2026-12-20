using Xunit;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class ImageRestartTests
{
    private const string Selection = "CERCANO_TEST_IMAGE_SELECTION";
    private const string Previous = "CERCANO_TEST_IMAGE_PREVIOUS";
    private const string Before = "Do not inspect this image or use tools. ";
    private const string After = " Reply only with OK.";
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    private sealed class ImageFactAttribute : FactAttribute
    {
        public ImageFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Selection)))
                Skip = "Requires a fresh disposable local-only selection. Set CERCANO_TEST_IMAGE_PREVIOUS to read after restart.";
        }
    }

    [ImageFact]
    public async Task SendOrRecoverAfterRestart()
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        using var session = await AgentSession.AttachPinnedAsync(Environment.GetEnvironmentVariable(Selection)!, token);
        try
        {
            var id = Environment.GetEnvironmentVariable(Previous);
            if (string.IsNullOrEmpty(id))
            {
                id = session.PinnedConversation!;
                var path = Path.GetTempFileName();
                byte[] bytes;
                try
                {
                    await File.WriteAllBytesAsync(path, Convert.FromBase64String(Png), token);
                    bytes = await File.ReadAllBytesAsync(path, token);
                }
                finally { File.Delete(path); }
                var image = new Agent.InlineImage { Index = 1, MediaType = "image/png", Data = Google.Protobuf.ByteString.CopyFrom(bytes) };
                var output = new TurnOutput(new());
                await foreach (var item in session.SendAsync(id, Before + "[image 1]" + After, [image], token))
                    output.Apply(item);
                Assert.True(output.Completed);
            }
            else Assert.NotEqual(session.PinnedConversation, id);
            var users = new List<Agent.PersistedTurn>();
            await foreach (var page in session.ReadHistoryAsync(id, token))
                users.AddRange(page.Turns.Where(t => t.Role == "user"));
            var turn = Assert.Single(users);
            Assert.Equal(id, turn.ConversationId);
            Assert.NotEmpty(turn.ContentJson);
            Assert.Collection(SavedBlocks.Read(turn),
                b => Assert.Equal(Before, b.Text),
                b => { Assert.Equal("image/png", b.MediaType); Assert.Equal(Convert.FromBase64String(Png), b.Data); },
                b => Assert.Equal(After, b.Text));
        }
        finally
        {
            using var close = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await session.ReleaseAsync(close.Token);
        }
    }
}
