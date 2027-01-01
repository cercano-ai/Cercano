using Grpc.Core;

namespace Cercano.Desktop;

public sealed partial class WorkspaceViewModel
{
    private CancellationTokenSource? profileReader;
    private bool profilePending;
    private string profileName = "";

    // "" while the state is unknown or the chat has no active profile.
    // Tracked only for a chat this window owns on a non-viewer session.
    public string ProfileLabel => Selected is { } chat && !Viewing && Owns(chat.Id)
        ? profileName.ToUpperInvariant() : "";

    public bool HasProfile => ProfileLabel.Length != 0;

    private void RaiseProfile()
    {
        Changed(nameof(ProfileLabel));
        Changed(nameof(HasProfile));
    }

    // Mirrors FollowRuntimeAsync (RuntimeFeed.cs): one reader per selection,
    // restarted whenever the selected chat or the session changes.
    private async Task FollowProfileAsync()
    {
        profileReader?.Cancel();
        profileName = "";
        RaiseProfile();
        var chat = Selected;
        if (Viewing || chat == null || !Owns(chat.Id) || agent is not ISessionProfileSession source) return;
        var id = chat.Id;
        var session = agent;
        var generation = inventoryVersion;
        using var read = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        profileReader = read;
        try
        {
            bool Current() => !read.IsCancellationRequested && ReferenceEquals(agent, session) &&
                generation == inventoryVersion && Selected?.Id == id;
            // One read first; the chip is optional, so a failure here stays silent.
            var state = await source.ReadProfileAsync(id, read.Token);
            if (!Current()) return;
            profileName = state.Active;
            RaiseProfile();
            await foreach (var change in source.ProfileChanges(id, read.Token))
            {
                if (!Current()) return;
                profileName = change;
                RaiseProfile();
            }
        }
        catch (Exception e) when (e is RpcException or IOException or InvalidOperationException
            or OperationCanceledException or ArgumentException) { }
        finally
        {
            // The stream ended (possibly with an error): stop quietly, no retry loop.
            if (profileReader == read) profileReader = null;
        }
    }

    internal async Task SetProfileAsync(string name)
    {
        if (Viewing || Selected is not { } chat || !Owns(chat.Id) || agent is not ISessionProfileSession session)
        {
            Status = "Not sent. Plan mode needs your own chat.";
            return;
        }
        if (profilePending) return; // one call only; a second call while one is pending is ignored
        profilePending = true;
        var leave = name is "" or "default";
        var id = chat.Id;
        var requested = leave ? "" : name;
        var ticket = NextModeTicket(id);
        try
        {
            var accepted = await session.SetProfileAsync(id, leave ? "default" : name, lifetime);
            // The sidebar row keeps its mode even after the user switches to another chat.
            if (accepted) ConfirmChatMode(id, session, requested, ticket);
            else RefreshChatMode(id);
            // Results for a chat or session that is no longer current are dropped.
            if (!ReferenceEquals(agent, session) || Selected?.Id != id) return;
            if (accepted)
            {
                profileName = requested;
                RaiseProfile();
                Status = requested.Length == 0 ? "Plan mode is off." :
                    requested == "plan" ? "Profile PLAN is on. The agent can only read and plan." :
                    $"Profile {requested.ToUpperInvariant()} is on.";
            }
            else
            {
                Status = "The agent did not accept that profile.";
            }
        }
        catch (Exception e) when (e is RpcException or InvalidOperationException or IOException)
        {
            RefreshChatMode(id);
            if (ReferenceEquals(agent, session) && Selected?.Id == id)
            {
                // Agent error text never reaches Status; re-read once quietly.
                Status = "Profile change not confirmed.";
                _ = RereadProfileAsync(id);
            }
        }
        catch (OperationCanceledException) { }
        finally { profilePending = false; }
    }

    private async Task RereadProfileAsync(string id)
    {
        try
        {
            if (agent is not ISessionProfileSession source) return;
            var session = agent;
            var state = await source.ReadProfileAsync(id, lifetime);
            if (!ReferenceEquals(agent, session) || Selected?.Id != id || lifetime.IsCancellationRequested) return;
            profileName = state.Active;
            RaiseProfile();
        }
        catch (Exception e) when (e is RpcException or IOException or InvalidOperationException
            or OperationCanceledException or ArgumentException) { }
    }
}
