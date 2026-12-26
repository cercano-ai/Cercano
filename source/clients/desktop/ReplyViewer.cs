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
        const string key = "cercano-viewer-lifetime";
        var cursor = new Agent.AttachConversationRequest { ConversationId = ViewedChat };
        string? lifetime = null;
        for (int attempt = 0; ; attempt++)
        {
            await using var reader = ReadConnection(attempt).GetAsyncEnumerator();
            while (true)
            {
                try
                {
                    if (!await reader.MoveNextAsync().ConfigureAwait(false)) yield break;
                }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.Unavailable &&
                    lifetime != null && attempt < 3 && !token.IsCancellationRequested)
                {
                    break;
                }
                catch (RpcException ex) when (attempt != 0 && ex.StatusCode == StatusCode.Unimplemented)
                {
                    // Never switch to saved history after a live session was established.
                    throw new InvalidDataException("Viewer continuity unavailable.", ex);
                }
                var item = reader.Current;
                yield return item;
                if (item.TurnGeneration > cursor.AfterTurnGeneration ||
                    (item.TurnGeneration == cursor.AfterTurnGeneration && item.EventSequence > cursor.AfterEventSequence))
                {
                    cursor.AfterTurnEpoch = item.TurnEpoch;
                    cursor.AfterTurnGeneration = item.TurnGeneration;
                    cursor.AfterEventSequence = item.EventSequence;
                }
            }
        }

        async IAsyncEnumerable<Agent.StreamProcessResponse> ReadConnection(int attempt)
        {
            // Reuse the original in-memory pin, not a possibly replaced selection file.
            using var replacement = attempt == 0 ? null : await ReconnectViewer(attempt, token).ConfigureAwait(false);
            var headers = new Metadata();
            if (lifetime != null) headers.Add(key, lifetime);
            using var stream = (replacement ?? this).client.ObserveReply(cursor.Clone(), headers, cancellationToken: token);
            var response = await stream.ResponseHeadersAsync.WaitAsync(token).ConfigureAwait(false);
            var ids = response.Where(h => h.Key == key).ToArray();
            if (ids.Length != 0 || lifetime != null)
            {
                if (ids.Length != 1 || ids[0].Value.Length != 32 || !ids[0].Value.All(char.IsAsciiHexDigitLower) ||
                    (lifetime != null && ids[0].Value != lifetime))
                    throw new InvalidDataException("Terminal session changed.");
                lifetime = ids[0].Value;
            }
            while (await stream.ResponseStream.MoveNext(token).ConfigureAwait(false))
                yield return stream.ResponseStream.Current;
        }
    }

    private async Task<AgentSession> ReconnectViewer(int attempt, CancellationToken token)
    {
        await Task.Delay(250 << (attempt - 1), token).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await ConnectAsync(Address, pin!, deadline.Token, observe: true, requireIsolation: isolated).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException("Viewer validation failed.", ex);
        }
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
        Changed(nameof(ShowRestartWithUpdate));
        Changed(nameof(ShowComposer));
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
