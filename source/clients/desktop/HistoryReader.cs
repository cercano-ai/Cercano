using System.Runtime.CompilerServices;
using Grpc.Core;
using Wire = global::Agent;
using Kind = global::Agent.ResumeConversationViewportFirstEvent.Types.Kind;

namespace Cercano.Desktop;

public sealed record HistoryPage(bool Prepend, IReadOnlyList<Wire.PersistedTurn> Turns, string DevWorkDir = "");

public static class HistoryReader
{
    public static async IAsyncEnumerable<HistoryPage> ReadAsync(Wire.Agent.AgentClient client, string id,
        [EnumeratorCancellation] CancellationToken token)
    {
        var (viewport, hasEvent) = await StartStreamAsync(() => client.StreamResumeConversationViewportFirst(
            new Wire.ResumeConversationViewportFirstRequest { ConversationId = id }, cancellationToken: token), token);
        if (viewport is not null)
        {
            using (viewport)
            {
                var reader = viewport.ResponseStream;
                var total = -1;
                var tailStart = 0;
                var before = 0;
                var hydrated = false;
                var backfilled = false;
                for (; hasEvent; hasEvent = await reader.MoveNext(token))
                {
                    var e = reader.Current;
                    if (e.Error.Length != 0)
                        throw InvalidViewport("the agent reported a resume error");
                    if (e.ConversationId != id)
                        throw InvalidViewport("conversation ID does not match the request");
                    if (total >= 0 && e.TotalTurns != total)
                        throw InvalidViewport("total turn count changed");

                    switch (e.Kind)
                    {
                        case Kind.Tail:
                            if (total >= 0 || e.StartIndex < 0 || e.StartIndex > e.TotalTurns ||
                                e.Turns.Count != e.TotalTurns - e.StartIndex ||
                                (e.TotalTurns > 0 && e.Turns.Count == 0))
                                throw InvalidViewport("invalid or duplicate tail");
                            total = e.TotalTurns;
                            before = tailStart = e.StartIndex;
                            if (e.Turns.Count != 0 || e.DevWorkDir.Length != 0)
                                yield return new HistoryPage(false, e.Turns.ToArray(), e.DevWorkDir);
                            break;
                        case Kind.Older:
                            if (total < 0 || backfilled || e.StartIndex < 0 || e.StartIndex >= before ||
                                e.Turns.Count != before - e.StartIndex)
                                throw InvalidViewport("older page is not contiguous with the loaded history");
                            before = e.StartIndex;
                            yield return new HistoryPage(true, e.Turns.ToArray());
                            break;
                        case Kind.HydrationComplete:
                            // Hydration can finish before, during, or after backfill.
                            if (total < 0 || hydrated || e.StartIndex != tailStart || e.Turns.Count != 0)
                                throw InvalidViewport("invalid or duplicate hydration completion");
                            hydrated = true;
                            break;
                        case Kind.BackfillComplete:
                            if (total < 0 || backfilled || before != 0 || e.StartIndex != 0 || e.Turns.Count != 0)
                                throw InvalidViewport("invalid or premature backfill completion");
                            backfilled = true;
                            break;
                        default:
                            throw InvalidViewport("unknown event kind");
                    }
                }

                // Read through the terminal gRPC status even after both markers arrive.
                if (!hydrated || !backfilled)
                    throw InvalidViewport("stream ended before hydration and backfill completed");
            }
            yield break;
        }

        var request = new Wire.ResumeConversationRequest { ConversationId = id };
        var (stream, hasChunk) = await StartStreamAsync(
            () => client.StreamResumeConversation(request, cancellationToken: token), token);
        if (stream is not null)
        {
            using (stream)
            {
                var reader = stream.ResponseStream;
                for (; hasChunk; hasChunk = await reader.MoveNext(token))
                {
                    var turns = reader.Current.Turns;
                    if (turns.Count != 0)
                        yield return new HistoryPage(false, turns.ToArray());
                }
            }
            yield break;
        }

        token.ThrowIfCancellationRequested();
        using var unary = client.ResumeConversationAsync(request, cancellationToken: token);
        var reply = await unary.ResponseAsync;
        if (reply.Turns.Count != 0)
            yield return new HistoryPage(false, reply.Turns.ToArray());
    }

    // Capability probing is limited to opening the RPC and reading its first message.
    // Once a message arrives (even an empty one), never replay the resume on another RPC.
    private static async Task<(AsyncServerStreamingCall<T>? Call, bool HasMessage)> StartStreamAsync<T>(
        Func<AsyncServerStreamingCall<T>> open, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        AsyncServerStreamingCall<T>? call = null;
        try
        {
            call = open();
            return (call, await call.ResponseStream.MoveNext(token));
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unimplemented && !token.IsCancellationRequested)
        {
            call?.Dispose();
            return (null, false);
        }
        catch
        {
            call?.Dispose();
            throw;
        }
    }

    private static InvalidDataException InvalidViewport(string reason) =>
        new($"Invalid viewport history: {reason}.");
}