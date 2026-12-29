using System.Text.Json;
using Grpc.Core;

namespace Cercano.Desktop;

// Error is set only for a failure in the chat that is still open. A cancelled pick has neither value.
internal readonly record struct SessionModelOutcome(SessionModelStatus? Saved, string? Error);

public sealed partial class WorkspaceViewModel
{
    private CancellationTokenSource? sessionModelPicker;
    // A confirmed choice being saved. The next turn waits for its outcome.
    private (string Chat, Task Done)? sessionModelWrite;
    // Last status the agent reported to this window. Null until read, or once it may be out of date.
    private (IAgentSession Agent, string Chat, SessionModelStatus Status)? knownSessionModel;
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

    private SessionModelStatus? KnownSessionModel => ShowSessionModel && knownSessionModel is { } known &&
        ReferenceEquals(known.Agent, agent) && known.Chat == selected?.Id ? known.Status : null;

    public bool HasSessionModelOverride => KnownSessionModel?.Override != null;

    public string SessionModelTip => KnownSessionModel is not { } known ? "Main chat model"
        : known.Override is { Tier: { Length: > 0 } tier } followed
            ? followed.Model.Length == 0 ? $"Main chat model: {tier} tier (not configured)"
                : $"Main chat model: {tier} tier, now {followed.Profile} / {followed.Model}"
        : known.Override is { } route ? $"Main chat model: {route.Profile} / {route.Model} (set for this chat)"
        : "Main chat model: Automatic (default routing)";

    private void KnowSessionModel(IAgentSession session, string chat, SessionModelStatus? status)
    {
        knownSessionModel = status == null ? null : (session, chat, status);
        SessionModelChanged();
    }

    // The agent can change the override itself through its session_model tool.
    private void ForgetSessionModel(string chat)
    {
        if (knownSessionModel?.Chat != chat) return;
        knownSessionModel = null;
        SessionModelChanged();
    }

    private static bool IsSessionModelTool(Agent.StreamProcessResponse message) =>
        message.ToolUseStart?.ToolName.EndsWith("session_model", StringComparison.Ordinal) == true;

    private void SessionModelChanged()
    {
        Changed(nameof(HasSessionModelOverride));
        Changed(nameof(SessionModelTip));
        Changed(nameof(CanPickSessionModel));
        Changed(nameof(ShowSessionModel));
    }

    private bool SavingSessionModel(string? chat) => sessionModelWrite is { } write && write.Chat == chat;

    private bool SessionModelEligible => !Viewing && MainVisible && agent is ISessionModelSession &&
        !lifetime.IsCancellationRequested && reading == null && selected is { } chat &&
        chat.Id == OwnerId && ReferenceEquals(modelHydratedRows, Transcript) &&
        modelHydratedInventory == inventoryVersion && !interrupted.Contains(chat.Id);

    /// Dismissing abandons the read or the choice. It never abandons a submitted change.
    internal async Task<SessionModelOutcome> PickSessionModelAsync(
        Func<SessionModelOffer, CancellationToken, Task<SessionModelChoice?>> confirm, CancellationToken dismissed = default)
    {
        if (!CanPickSessionModel || agent is not ISessionModelSession session || selected is not { } chat) return default;
        var owner = agent;
        var rows = Transcript;
        var version = inventoryVersion;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        sessionModelPicker = request;
        var changing = false;
        using var dismissal = dismissed.Register(() => { if (!changing) request.Cancel(); });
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
            if (!IsCurrent()) return default;
            var offer = await session.ReadSessionModelAsync(chat.Id, chat.Project, request.Token);
            if (!IsCurrent()) return default;
            KnowSessionModel(owner, chat.Id, offer.Status);
            var choice = await confirm(offer, request.Token);
            if (!IsCurrent() || choice == null || !offer.SupportsOwnedChange) return default;
            changing = true;
            sessionModelWrite = (chat.Id, saved.Task);
            UpdateActions();
            var result = await offer.ApplyAsync(choice, request.Token);
            if (!IsCurrent())
            {
                ForgetSessionModel(chat.Id);
                return default;
            }
            KnowSessionModel(owner, chat.Id, result);
            Status = result.Override == null
                ? "Chat model override cleared · normal routing for the next message"
                : $"Chat model for the next message: {result.EffectiveLabel}";
            return new(result, null);
        }
        catch (Exception ex) when (ex is RpcException or JsonException or InvalidDataException or IOException
            or InvalidOperationException or OperationCanceledException)
        {
            // After a failed read or write the earlier status is no longer known to be right.
            var current = IsCurrent();
            if (changing || current) ForgetSessionModel(chat.Id);
            if (!current) return default;
            Status = changing
                ? "Chat model change was not confirmed. Check the current status before trying again."
                : "Could not read this chat’s model status.";
            return new(null, Status);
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
