using Grpc.Core;
using System.Runtime.CompilerServices;

namespace Cercano.Desktop;

public interface IReplyViewer
{
    IAsyncEnumerable<Agent.StreamProcessResponse> Replies(CancellationToken token);
    Task<Agent.GetConversationTurnsResponse> Snapshot(CancellationToken token);
}

public sealed partial class AgentSession : IReplyViewer
{
    private string ViewedChat => viewer ? pin!.Conversation : throw new InvalidOperationException();

    public async IAsyncEnumerable<Agent.StreamProcessResponse> Replies([EnumeratorCancellation] CancellationToken token)
    {
        using var stream = client.ObserveReply(new() { ConversationId = ViewedChat }, cancellationToken: token);
        while (await stream.ResponseStream.MoveNext(token).ConfigureAwait(false))
            yield return stream.ResponseStream.Current;
    }

    public async Task<Agent.GetConversationTurnsResponse> Snapshot(CancellationToken token)
    {
        using var call = client.GetConversationTurnsAsync(new() { ConversationId = ViewedChat },
            deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: token);
        return await call.ResponseAsync;
    }
}

public sealed partial class WorkspaceViewModel
{
    public bool Viewing { get; private set; }

    public async Task WatchAsync(IReplyViewer source, CancellationToken token)
    {
        if (Viewing || agent != null) throw new InvalidOperationException();
        Viewing = true;
        Changed(nameof(Viewing));
        Changed(nameof(Title));
        Status = "Read only · waiting for terminal reply";
        var output = new TurnOutput(Transcript);
        string? epoch = null;
        ulong generation = 0, sequence = 0;
        try
        {
            try
            {
                await foreach (var item in source.Replies(token))
                {
                    token.ThrowIfCancellationRequested();
                    if (item.TurnEpoch.Length == 0 || item.TurnGeneration == 0 || item.EventSequence == 0 ||
                        (epoch != null && epoch != item.TurnEpoch)) throw new InvalidDataException();
                    epoch = item.TurnEpoch;
                    if (generation > item.TurnGeneration) continue;
                    if (generation != item.TurnGeneration)
                    {
                        output.Finish();
                        generation = item.TurnGeneration;
                        sequence = 0;
                    }
                    // Other event types are filtered at the host, so gaps are expected.
                    if (item.EventSequence <= sequence) continue;
                    sequence = item.EventSequence;
                    if (item.TokenDelta != null) output.Apply(item);
                    else if (item.FinalResponse != null) output.Finish();
                    else throw new InvalidDataException();
                    Status = "Read only · following terminal replies";
                }
                Status = "Read only · live viewing ended";
            }
            catch (RpcException ex) when (epoch == null && ex.StatusCode == StatusCode.Unimplemented)
            {
                var saved = await source.Snapshot(token);
                foreach (var turn in saved.Turns.Where(t => t.Kind == "text" && t.Role is "user" or "assistant"))
                    Transcript.Append(new TranscriptRow($"saved:{Transcript.Count}",
                        turn.Role == "user" ? TranscriptKind.User : TranscriptKind.Assistant,
                        (turn.Body.Length == 0 ? turn.Preview : turn.Body) + (turn.Truncated ? " … [shortened]" : "")));
                Status = "Read only · saved messages only · agent does not support live viewing";
            }
        }
        catch (Exception ex) when (ex is RpcException or OperationCanceledException or InvalidDataException or IOException)
        {
            if (!token.IsCancellationRequested) Status = "Read only · lost access to terminal replies";
        }
        finally { output.Finish(); }
    }
}
