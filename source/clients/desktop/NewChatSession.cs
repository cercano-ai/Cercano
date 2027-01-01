using System.Runtime.CompilerServices;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Core.Interceptors;

namespace Cercano.Desktop;

internal interface INewChatSession
{
    /// Accepts an offered new chat. Sent at most once per prompt; never falls back to another decision RPC.
    Task<Agent.ExecuteInNewChatResponse> ExecuteInNewChatAsync(string chat, string tool, string prompt,
        ByteString proof, Agent.NewChatDestinationKind destination, CancellationToken token);

    /// The session that can watch and answer the started chat. A pinned client gets a separate one for that chat.
    Task<IAgentSession> OpenStartedChatAsync(string child, CancellationToken token) => Task.FromResult((IAgentSession)this);

    /// Watches a chat without starting a turn in it. Never starts, stops or answers anything.
    IAsyncEnumerable<Agent.StreamProcessResponse> WatchChatAsync(string chat, Agent.StreamProcessResponse? after,
        CancellationToken token);
}

public sealed partial class AgentSession : INewChatSession
{
    // Creating a worktree can take minutes. This only bounds a connection that never answers.
    private static readonly TimeSpan NewChatDeadline = TimeSpan.FromMinutes(15);

    async Task<Agent.ExecuteInNewChatResponse> INewChatSession.ExecuteInNewChatAsync(string chat, string tool, string prompt,
        ByteString proof, Agent.NewChatDestinationKind destination, CancellationToken token)
    {
        if (viewer || pin?.Conversation != chat) throw new InvalidOperationException("New chats are not available on this connection.");
        ArgumentException.ThrowIfNullOrWhiteSpace(chat);
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        if (destination is not (Agent.NewChatDestinationKind.ManagedWorktree or Agent.NewChatDestinationKind.SharedFolder))
            throw new ArgumentOutOfRangeException(nameof(destination));
        return await client.ExecuteInNewChatAsync(new()
        {
            ConversationId = chat, ToolUseId = tool, InputRequestId = prompt, DecisionProof = proof, Destination = destination
        }, deadline: DateTime.UtcNow + NewChatDeadline, cancellationToken: token);
    }

    // The host already owns the new chat. Acquiring it there returns that ownership; nothing is transferred.
    async Task<IAgentSession> INewChatSession.OpenStartedChatAsync(string child, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(child);
        if (viewer) throw new InvalidOperationException();
        if (pin == null) throw new InvalidOperationException("New chats are not available on this connection.");
        if (pin.Conversation == child) return this;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        await transportGate.WaitAsync(budget.Token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            if (releaseStarted) throw new InvalidOperationException("Session release has already started.");
            var control = new Agent.Agent.AgentClient(CurrentTransport.Channel.Intercept(_ => pin.Authentication));
            var owned = await pin.AcquireConversationAsync(control, child, budget.Token).ConfigureAwait(false);
            return await ConnectAsync(owned.Address, owned, budget.Token, requireIsolation: isolated).ConfigureAwait(false);
        }
        finally { transportGate.Release(); }
    }

    async IAsyncEnumerable<Agent.StreamProcessResponse> INewChatSession.WatchChatAsync(string chat,
        Agent.StreamProcessResponse? after, [EnumeratorCancellation] CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chat);
        var request = new Agent.AttachConversationRequest { ConversationId = chat, ObserveInputRequests = true };
        if (after != null)
        {
            request.AfterTurnEpoch = after.TurnEpoch;
            request.AfterTurnGeneration = after.TurnGeneration;
            request.AfterEventSequence = after.EventSequence;
        }
        using var call = client.AttachConversation(request, cancellationToken: token);
        while (await call.ResponseStream.MoveNext(token).ConfigureAwait(false)) yield return call.ResponseStream.Current;
    }
}
