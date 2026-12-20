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

    public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
        SendAsync(id, text, [], token);

    public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
        IReadOnlyList<Agent.InlineImage> images,
        [EnumeratorCancellation] CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (pin != null && pin.Conversation != id) throw new InvalidOperationException("Wrong pinned conversation.");
        var request = new Agent.ProcessRequestRequest { ConversationId = id, Input = text };
        request.Images.AddRange(images);
        using var call = client.StreamProcessRequest(request, cancellationToken: token);
        while (await call.ResponseStream.MoveNext(token).ConfigureAwait(false))
            yield return call.ResponseStream.Current;
    }
}
