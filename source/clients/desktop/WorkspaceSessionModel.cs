using System.Text.Json;
using Grpc.Core;

namespace Cercano.Desktop;

public sealed partial class WorkspaceViewModel
{
    private CancellationTokenSource? sessionModelPicker;
    // A confirmed choice being saved. The next turn waits for its outcome.
    private (string Chat, Task Done)? sessionModelWrite;
    private TranscriptRows? modelHydratedRows;
    private long modelHydratedInventory;

    public WorkspaceViewModel()
    {
        // Existing workspace transitions publish these notifications, including the
        // CanStop notification from UpdateActions when a read or turn starts/ends.
        PropertyChanged += (_, e) =>
        {
            // A successful history read removes the interruption marker before publishing
            // Status, while the read is still scoped to this transcript and inventory.
            if (e.PropertyName == nameof(Status) && reading != null && selected is { } hydrated &&
                hydrated.Id == OwnerId && !interrupted.Contains(hydrated.Id))
            {
                modelHydratedRows = Transcript;
                modelHydratedInventory = inventoryVersion;
            }
            if (e.PropertyName is nameof(Selected) or nameof(Transcript) or nameof(MainVisible)
                or nameof(Viewing) or nameof(CanStop)) SessionModelChanged();
        };
    }

    // The agent reads the override once at the start of each turn, so a working chat
    // can change it: the running turn keeps its model and the next one uses the choice.
    public bool CanPickSessionModel => sessionModelPicker == null && SessionModelEligible;

    /// The model control stays in place while its picker is open.
    public bool ShowSessionModel => SessionModelEligible;

    private void SessionModelChanged()
    {
        Changed(nameof(CanPickSessionModel));
        Changed(nameof(ShowSessionModel));
    }

    private bool SavingSessionModel(string? chat) => sessionModelWrite is { } write && write.Chat == chat;

    private bool SessionModelEligible => !Viewing && MainVisible && agent is ISessionModelSession &&
        !lifetime.IsCancellationRequested && reading == null && selected is { } chat &&
        chat.Id == OwnerId && ReferenceEquals(modelHydratedRows, Transcript) &&
        modelHydratedInventory == inventoryVersion && !interrupted.Contains(chat.Id);

    internal async Task PickSessionModelAsync(
        Func<SessionModelOffer, CancellationToken, Task<SessionModelChoice?>> confirm)
    {
        if (!CanPickSessionModel || agent is not ISessionModelSession session || selected is not { } chat) return;
        var rows = Transcript;
        var version = inventoryVersion;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        sessionModelPicker = request;
        var changing = false;
        // Once submitted, a change survives the turn stopping or its history reloading.
        bool IsCurrent() => !request.IsCancellationRequested && ReferenceEquals(agent, session) &&
            selected?.Id == chat.Id && inventoryVersion == version &&
            (changing ? !Viewing : SessionModelEligible && ReferenceEquals(Transcript, rows));
        void GuardScope(object? _, System.ComponentModel.PropertyChangedEventArgs __)
        {
            if (!IsCurrent()) request.Cancel();
        }

        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PropertyChanged += GuardScope;
        try
        {
            SessionModelChanged();
            UpdateSidebarNewChat();
            if (!IsCurrent()) return;
            var offer = await session.ReadSessionModelAsync(chat.Id, chat.Project, request.Token);
            if (!IsCurrent()) return;
            var choice = await confirm(offer, request.Token);
            if (!IsCurrent() || choice == null || !offer.SupportsOwnedChange) return;
            changing = true;
            sessionModelWrite = (chat.Id, saved.Task);
            UpdateActions();
            var result = await offer.ApplyAsync(choice, request.Token);
            if (IsCurrent()) Status = result.Override == null
                ? "Chat model override cleared · normal routing for the next message"
                : $"Chat model for the next message: {result.EffectiveLabel}";
        }
        catch (Exception ex) when (ex is RpcException or JsonException or InvalidDataException or IOException
            or InvalidOperationException or OperationCanceledException)
        {
            if (IsCurrent()) Status = changing
                ? "Chat model change was not confirmed. Check the current status before trying again."
                : "Could not read this chat’s model status.";
        }
        finally
        {
            PropertyChanged -= GuardScope;
            sessionModelPicker = null;
            sessionModelWrite = null;
            saved.SetResult();
            SessionModelChanged();
            UpdateActions();
        }
    }
}
