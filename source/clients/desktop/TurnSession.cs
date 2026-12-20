using System.Runtime.CompilerServices;

namespace Cercano.Desktop;

public interface ITurnSession
{
    string? PinnedConversation { get; }
    IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token);
}

public sealed partial class AgentSession : ITurnSession
{
    public string? PinnedConversation => pin?.Conversation;

    public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
        [EnumeratorCancellation] CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (pin != null && pin.Conversation != id) throw new InvalidOperationException("Wrong pinned conversation.");
        using var call = client.StreamProcessRequest(new() { ConversationId = id, Input = text }, cancellationToken: token);
        while (await call.ResponseStream.MoveNext(token).ConfigureAwait(false))
            yield return call.ResponseStream.Current;
    }
}
