namespace Cercano.Desktop;

internal static class ChatActivity
{
    // Conversation.last_turn_at is Unix seconds. An omitted proto3 scalar is 0;
    // Go's zero time can also appear as a negative Unix timestamp.
    internal static DateTimeOffset? FromWire(long seconds) =>
        seconds > 0 && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    // Lists and single-chat reads can arrive out of order or lag a local send.
    internal static DateTimeOffset? Latest(DateTimeOffset? current, DateTimeOffset? incoming) =>
        (current == null || incoming > current ? incoming : current)?.ToUniversalTime();
}
