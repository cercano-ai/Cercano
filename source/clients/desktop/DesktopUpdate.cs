namespace Cercano.Desktop;

// Restart with Update: an explicit Help action that hands the pinned chat to a
// host-provided callback, which builds, relaunches and closes this app. Nothing
// here starts automatically; the callback runs only from RestartWithUpdate.
public sealed partial class WorkspaceViewModel
{
    private Func<string, CancellationToken, Task>? startDesktopUpdate;
    private bool updating;
    private string updateStatus = "";

    /// Provided by the host before LoadAsync. Receives the pinned chat ID and the
    /// session lifetime; on success it is responsible for closing the app.
    internal Func<string, CancellationToken, Task>? StartDesktopUpdate
    {
        get => startDesktopUpdate;
        set { startDesktopUpdate = value; UpdateActions(); }
    }

    public bool ShowRestartWithUpdate => startDesktopUpdate != null && !Viewing;
    public bool CanRestartWithUpdate => ShowRestartWithUpdate && !updating && !ChangingChat && !DraftHandoffPending;

    /// Fixed progress or refusal text shown in the Help overlay. Never carries error details.
    public string UpdateStatus
    {
        get => updateStatus;
        private set
        {
            updateStatus = value;
            Changed();
            Changed(nameof(HasUpdateStatus));
        }
    }
    public bool HasUpdateStatus => updateStatus.Length != 0;

    public bool Updating => updating;

    internal void ReportUpdateStage(string message)
    {
        if (updating) UpdateStatus = message;
    }

    internal bool CanFinishDesktopUpdate => updating && UpdateBlocker(duringUpdate: true) == null;

    private string? UpdateBlocker(bool duringUpdate = false)
    {
        if (lifetime.IsCancellationRequested || agent == null) return "Restart with Update is unavailable. Connect to your chat first.";
        if (OwnerId is not { } owner || Selected?.Id != owner) return "Restart with Update needs your own chat selected. Return to your chat first.";
        if (LostControl) return "Restart with Update is unavailable. This client lost control of the chat.";
        if (!duringUpdate && ChangingChat) return "Finish changing chats before restarting with the update.";
        if (active.Count > 0 || prompts.Count > 0) return "Wait for the current reply to finish before restarting with the update.";
        if (reading != null || interrupted.Contains(owner)) return "Wait for the chat to finish loading before restarting with the update.";
        if (resolvingRepo || openingContext || sessionModelPicker != null) return "Finish the current action before restarting with the update.";
        return null;
    }

    public async Task RestartWithUpdate()
    {
        if (!ShowRestartWithUpdate || updating || DraftHandoffPending) return;
        if (UpdateBlocker() is { } refusal)
        {
            UpdateStatus = Status = refusal;
            return;
        }
        var start = startDesktopUpdate!;
        var chat = OwnerId!;
        var token = lifetime;
        updating = true;
        Changed(nameof(Updating));
        ChangingChat = true;
        UpdateStatus = "Building the update… Preparing the build.";
        UpdateActions();
        try
        {
            await start(chat, token);
            if (!token.IsCancellationRequested) UpdateStatus = "Update started. Cercano will close and reopen your chat.";
        }
        catch (Exception)
        {
            UnlockUpdateDrafts();
            // The callback's error text can carry paths or build output: never shown.
            UpdateStatus = Status = "Update did not start. Your chat is unchanged. Check the build, then try again.";
        }
        finally
        {
            updating = false;
            Changed(nameof(Updating));
            ChangingChat = false;
            UpdateActions();
        }
    }
}
