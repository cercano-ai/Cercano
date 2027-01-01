using System.Runtime.CompilerServices;
using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

/// <summary>The working mode shown beside a chat title. Unknown modes and other profiles are Default.</summary>
public enum ChatMode { Default, Planning, Autonomous }

internal interface IChatModeFeed : ISessionProfileSession
{
    /// Profile changes for every chat this session can vouch for. The first item has an empty chat:
    /// it marks a new subscription, so current values must be read after it.
    IAsyncEnumerable<(string Chat, string Profile)> ModeChanges(CancellationToken token);
}

public sealed partial class AgentSession : IChatModeFeed
{
    async IAsyncEnumerable<(string Chat, string Profile)> IChatModeFeed.ModeChanges(
        [EnumeratorCancellation] CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        using var events = client.SubscribeEvents(new Wire.SubscribeEventsRequest(), cancellationToken: linked.Token);
        yield return ("", "");
        while (await events.ResponseStream.MoveNext(linked.Token).ConfigureAwait(false))
            if (events.ResponseStream.Current.SessionProfileChanged is { ConversationId.Length: > 0 } change &&
                (pin == null || pin.Conversation == change.ConversationId))
                yield return (change.ConversationId, NormalizeProfile(change.Profile));
    }
}

// Sidebar modes. Each live session has one event subscription, started when a row first asks.
// A pinned session vouches only for its own chat; other chats show the mode in the chat list.
public sealed partial class WorkspaceViewModel
{
    private sealed class ModeFeed(IChatModeFeed source, CancellationTokenSource stop)
    {
        public IChatModeFeed Source => source;
        public CancellationTokenSource Stop => stop;
        public HashSet<string> Wanted { get; } = new(StringComparer.Ordinal);
        public SemaphoreSlim Reads { get; } = new(4);
        public bool Subscribed { get; set; }
    }

    private readonly Dictionary<object, ModeFeed> modeFeeds = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, (object Session, string Profile)> chatModes = new(StringComparer.Ordinal);
    // The latest read, change or set for a chat wins; older replies are dropped.
    private readonly Dictionary<string, long> modeTickets = new(StringComparer.Ordinal);

    // Modes from the agent's chat list, used only for chats without a live value.
    private readonly Dictionary<string, string> listedModes = new(StringComparer.Ordinal);
    // Bumped with every live value, so an older list can't revert it.
    private readonly Dictionary<string, long> modeEdits = new(StringComparer.Ordinal);

    internal event Action<string>? ChatModeChanged;
    internal Func<TimeSpan, CancellationToken, Task> ModeRetryDelay { get; set; } = Task.Delay;

    internal ChatMode ChatModeOf(string id) =>
        (chatModes.TryGetValue(id, out var known) && ReferenceEquals(ModeSession(id), known.Session)
            ? known.Profile : listedModes.GetValueOrDefault(id)) switch
        {
            "plan" => ChatMode.Planning,
            "autonomous" => ChatMode.Autonomous,
            _ => ChatMode.Default
        };

    private Dictionary<string, long> ModeEdits() => new(modeEdits, StringComparer.Ordinal);

    // edits: ModeEdits() from before the list was requested.
    private void ApplyListedModes(IReadOnlyList<ChatSummary> listed, IReadOnlyDictionary<string, long> edits)
    {
        var fresh = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var chat in listed)
            if (chat.Profile.Length != 0) fresh[chat.Id] = chat.Profile;
        foreach (var id in listedModes.Keys.Union(fresh.Keys).ToArray())
        {
            if (modeEdits.GetValueOrDefault(id) != edits.GetValueOrDefault(id)) continue;
            var before = ChatModeOf(id);
            if (fresh.TryGetValue(id, out var profile)) listedModes[id] = profile;
            else listedModes.Remove(id);
            if (ChatModeOf(id) != before) ChatModeChanged?.Invoke(id);
        }
    }

    private IAgentSession? ModeSession(string id)
    {
        if (Viewing || lifetime.IsCancellationRequested) return null;
        var session = OwnerId is { } pin && pin != id ? retained.GetValueOrDefault(id) : agent;
        return session != null && IsLiveOwner(session) ? session : null;
    }

    /// <summary>Called when a row appears. Reads the mode once, then follows changes.</summary>
    internal void WatchChatMode(string id)
    {
        if (ModeSession(id) is not IChatModeFeed source) return;
        if (modeFeeds.TryGetValue(source, out var feed) && !feed.Stop.IsCancellationRequested)
        {
            if (feed.Wanted.Add(id)) _ = ReadChatModeAsync(feed, id);
            return;
        }
        var stop = source is AgentSession session
            ? CancellationTokenSource.CreateLinkedTokenSource(lifetime, session.Closing)
            : CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        feed = new(source, stop);
        feed.Wanted.Add(id);
        modeFeeds[source] = feed;
        _ = FollowChatModesAsync(feed, stop.Token);
    }

    /// <summary>Reads a shown chat again, for example after a turn that may have changed its mode.</summary>
    internal void RefreshChatMode(string id)
    {
        if (ModeSession(id) is { } session && modeFeeds.TryGetValue(session, out var feed) && feed.Wanted.Contains(id))
            _ = ReadChatModeAsync(feed, id);
    }

    private long NextModeTicket(string id) => modeTickets[id] = modeTickets.GetValueOrDefault(id) + 1;

    // Records a confirmed value. After an overlapping read or change the order is unknown, so read again.
    private void ConfirmChatMode(string id, object session, string profile, long ticket)
    {
        if (modeTickets.GetValueOrDefault(id) != ticket) RefreshChatMode(id);
        else if (ReferenceEquals(ModeSession(id), session)) PublishChatMode(id, session, profile);
    }

    private void PublishChatMode(string id, object session, string profile)
    {
        chatModes[id] = (session, profile);
        listedModes.Remove(id); // older than this value
        modeEdits[id] = modeEdits.GetValueOrDefault(id) + 1;
        if (profile == "autonomous") RestoreExecution(session, id);
        ChatModeChanged?.Invoke(id);
    }

    private async Task FollowChatModesAsync(ModeFeed feed, CancellationToken token)
    {
        try
        {
            await Task.Yield(); // never run a call inside the row's layout pass
            if (feed.Source is AgentSession owner) _ = StopOnControlLost(owner);
            for (var failures = 0; !token.IsCancellationRequested; failures++)
            {
                try
                {
                    await foreach (var (chat, profile) in feed.Source.ModeChanges(token))
                    {
                        if (token.IsCancellationRequested) return;
                        if (chat.Length == 0)
                        {
                            feed.Subscribed = true;
                            foreach (var id in feed.Wanted) _ = ReadChatModeAsync(feed, id);
                            continue;
                        }
                        failures = 0;
                        NextModeTicket(chat);
                        if (ReferenceEquals(ModeSession(chat), feed.Source)) PublishChatMode(chat, feed.Source, profile);
                    }
                }
                catch (RpcException e) when (e.StatusCode is StatusCode.Unimplemented or StatusCode.PermissionDenied
                    or StatusCode.Unauthenticated)
                {
                    // Changes cannot be followed here, so a shown mode could go stale.
                    feed.Subscribed = false;
                    ForgetChatModes(feed.Source);
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (Exception e) when (e is RpcException or IOException or InvalidOperationException) { }
                feed.Subscribed = false;
                await ModeRetryDelay(TimeSpan.FromSeconds(1 << Math.Min(failures, 5)), token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            feed.Subscribed = false;
            if (ReferenceEquals(modeFeeds.GetValueOrDefault(feed.Source), feed))
            {
                modeFeeds.Remove(feed.Source);
                ForgetChatModes(feed.Source);
            }
            feed.Stop.Cancel();
            feed.Stop.Dispose();
        }

        async Task StopOnControlLost(AgentSession session)
        {
            try
            {
                await session.ControlLost.WaitAsync(token);
                feed.Stop.Cancel();
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
        }
    }

    private async Task ReadChatModeAsync(ModeFeed feed, string id)
    {
        if (!feed.Subscribed) return; // the next subscription reads every wanted chat
        var token = feed.Stop.Token;
        var ticket = NextModeTicket(id);
        bool Current() => !token.IsCancellationRequested && feed.Subscribed && modeTickets.GetValueOrDefault(id) == ticket;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await feed.Reads.WaitAsync(token);
                    SessionProfileState state;
                    try { state = await feed.Source.ReadProfileAsync(id, token); }
                    finally { feed.Reads.Release(); }
                    if (Current()) ConfirmChatMode(id, feed.Source, state.Active, ticket);
                    return;
                }
                catch (Exception e) when (e is RpcException or IOException or InvalidOperationException)
                {
                    if (modeTickets.GetValueOrDefault(id) != ticket) return;
                    if (attempt == 2 || !Current() || e is RpcException { StatusCode: StatusCode.Unimplemented })
                    {
                        // Unknown: show nothing rather than an old mode.
                        if (chatModes.Remove(id)) ChatModeChanged?.Invoke(id);
                        return;
                    }
                }
                await ModeRetryDelay(TimeSpan.FromSeconds(1 << attempt), token);
                if (!Current()) return;
            }
        }
        catch (OperationCanceledException) { }
    }

    private void ForgetChatModes(object session)
    {
        foreach (var id in chatModes.Where(m => ReferenceEquals(m.Value.Session, session)).Select(m => m.Key).ToArray())
        {
            chatModes.Remove(id);
            ChatModeChanged?.Invoke(id);
        }
    }
}
