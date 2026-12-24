using Grpc.Core;

namespace Cercano.Desktop;

// The offer is captured once and stays pending until the user answers it (terminal
// parity: the turn ending does not clear it); an immutable record keeps the exact
// shown payload bound to the buttons that answer it.
public sealed record RolloverPrompt(string OfferId, string Reason, string Preview, bool Pinned,
    Func<RolloverPrompt, bool, Task> Decide)
{
    public string Heading => "Start a fresh session?";
    public bool HasPreview => Preview.Length != 0;
}

public sealed partial class WorkspaceViewModel
{
    private readonly Dictionary<string, RolloverPrompt> rollovers = new();
    public RolloverPrompt? CurrentRollover =>
        !MainVisible || Viewing || selected == null ? null : rollovers.GetValueOrDefault(selected.Id);

    // Called from the stream loop while the turn is still running. The offer for a
    // chat stays pending until answered; a second offer for the same chat is ignored.
    internal void OfferRollover(string chat, string offerId, string reason, string preview)
    {
        if (Viewing || rollovers.ContainsKey(chat) || !Owns(chat)) return;
        // A pinned session keeps the conversation pin, so the server refuses
        // Accept/Decline for it: the offer is informational only.
        var pinned = agent is ITurnSession { PinnedConversation: { } pin } && pin == chat;
        rollovers[chat] = new(offerId, reason, preview, pinned, Decide);
        UpdateActions();
        return;

        async Task Decide(RolloverPrompt shown, bool accept) => await DecideRolloverAsync(shown, accept);
    }

    internal async Task DecideRolloverAsync(RolloverPrompt shown, bool accept)
    {
        var chat = selected?.Id;
        // Single use: the same shown prompt can only be answered once.
        if (chat == null || !ReferenceEquals(rollovers.GetValueOrDefault(chat), shown) ||
            !ReferenceEquals(CurrentRollover, shown)) return;
        rollovers.Remove(chat);
        UpdateActions();
        // Pinned offers are informational: Dismiss removes the prompt and never
        // contacts the agent.
        if (shown.Pinned || agent is not IRolloverSession service) return;
        var session = agent;
        var token = lifetime;
        var version = inventoryVersion;
        if (accept)
        {
            string? fresh;
            try { fresh = await service.AcceptRolloverAsync(shown.OfferId, chat, token); }
            catch (RpcException)
            {
                // Never show agent error text; mirror the terminal's failure line.
                fresh = null;
            }
            catch (OperationCanceledException) { return; }
            catch (InvalidOperationException) { fresh = null; }
            // A late answer for another session or generation is dropped.
            if (session != agent || token != lifetime || version != inventoryVersion) return;
            if (string.IsNullOrEmpty(fresh))
            {
                Status = "Rollover could not start.";
                RolloverNote(chat, "Rollover could not start.");
                return;
            }
            startedHere.Add(fresh);
            // The same chat-list mutation the rename path uses: update the inventory,
            // notify, then select the new chat with a reload.
            var entry = history.FirstOrDefault(c => c.Id == fresh) ?? new(fresh, "New chat", "", "");
            if (history.All(c => c.Id != fresh))
            {
                history = [entry, ..history];
                connectedStatus = $"{endpoint}  ·  {history.Count} chats";
                Changed(nameof(Chats));
                Changed(nameof(Sidebar));
            }
            if (selected?.Id != chat)
            {
                // The user left the offer chat while the accept was in flight: report
                // where they are instead of yanking the selection.
                RolloverNote(chat, "↪ Rolled over to a fresh session — continuing there.");
                Status = "Rolled over to a fresh session.";
                return;
            }
            Selected = entry;
            var load = HistoryLoaded;
            await load;
            if (session != agent || token != lifetime || version != inventoryVersion) return;
            if (selected?.Id == fresh)
            {
                Transcript.Append(new(Guid.NewGuid().ToString(), TranscriptKind.Info,
                    "↪ Rolled over to a fresh session — continuing there."));
            }
            else RolloverNote(chat, "↪ Rolled over to a fresh session — continuing there.");
        }
        else
        {
            // The terminal decline is sent in the background; failures stay silent.
            _ = DeclineInBackground(service, shown.OfferId, chat, token);
            RolloverNote(chat, "Staying in this session.");
        }
    }

    private async Task DeclineInBackground(IRolloverSession service, string offerId, string chat,
        CancellationToken token)
    {
        try { await service.DeclineRolloverAsync(offerId, chat, token); }
        catch (Exception ex) when (ex is RpcException or OperationCanceledException or IOException
            or InvalidOperationException)
        {
            // Fire-and-forget in the terminal too; nothing is retried or surfaced.
        }
    }

    // A rollover note lands on the transcript that can still carry it: the active
    // turn's rows, or the displayed transcript when the chat is selected.
    private void RolloverNote(string chat, string text)
    {
        var rows = active.TryGetValue(chat, out var reply) ? reply.Rows
            : selected?.Id == chat ? Transcript : null;
        rows?.Append(new(Guid.NewGuid().ToString(), TranscriptKind.Info, text));
    }
}
