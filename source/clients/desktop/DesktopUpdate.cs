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

    /// Progress, refusal or sanitized failure text shown in Help and the rebuild popover.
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

    /// Sanitized details of the last failed attempt, for copying. Empty otherwise.
    public string UpdateError { get; private set; } = "";
    public bool HasUpdateError => UpdateError.Length != 0;
    public string UpdateCopyLabel { get; private set; } = "Copy error details";

    /// Provided by the host; null in tests and wherever updates are unavailable.
    internal UpdateLog? UpdateLog { get; set; }

    private void SetUpdateError(string details)
    {
        UpdateError = details;
        Changed(nameof(UpdateError));
        Changed(nameof(HasUpdateError));
        SetUpdateCopyLabel("Copy error details");
    }

    internal void ReportUpdateCopy(bool copied) => SetUpdateCopyLabel(copied ? "Copied" : "Could not copy. Try again");

    private void SetUpdateCopyLabel(string label)
    {
        UpdateCopyLabel = label;
        Changed(nameof(UpdateCopyLabel));
    }

    public bool Updating => updating;

    internal void ReportUpdateStage(string message)
    {
        if (updating) UpdateStatus = message;
    }

    internal bool CanFinishDesktopUpdate => updating && UpdateBlocker(duringUpdate: true) == null;

    private string? UpdateBlocker(bool duringUpdate = false)
    {
        if (lifetime.IsCancellationRequested || agent == null) return "Restart with Update is unavailable. Connect to your chat first.";
        if (OwnerId is not { } owner) return "Restart with Update needs a pinned chat.";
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
        SetUpdateError("");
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
        catch (Exception) when (token.IsCancellationRequested)
        {
            UnlockUpdateDrafts(); // the app is closing: not a failed update
            UpdateStatus = Status = "Update did not start. Your chat is unchanged.";
        }
        catch (Exception error)
        {
            UnlockUpdateDrafts();
            // Other exceptions can carry paths or build output: From keeps only their type.
            var failure = UpdateFailure.From(error, UpdateStep.Preflight);
            var log = UpdateLog == null ? "" : await UpdateLog.SaveAsync(failure)
                ? $"\nLog: {UpdateLog.Location}" : "\nThe log could not be saved. Copy the error details instead.";
            var exit = failure.ExitCode is { } code ? $" (exit status {code})" : "";
            SetUpdateError(failure.Details);
            UpdateStatus = $"Update did not start. Your chat is unchanged.\nFailed step: {failure.StepName}{exit}\n{failure.Reason}{log}\nFix the problem, then try again.";
            Status = $"Update did not start. Failed step: {failure.StepName}. Your chat is unchanged.";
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
