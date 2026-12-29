using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace Cercano.Desktop;

// Closed schema: no input strings, exceptions, or application identifiers reach the writer.
internal enum InteractionEvent
{
    SidebarSelection, ComposerState, ResumeAttempt, ResumeOutcome, ShortcutAttempt, Submit, Dispatch, DispatchOutcome,
    NewChatClick, NewChatStart, NewChatBlocked, NewChatAcquisition, NewChatAdoption
}
internal enum InteractionOutcome
{
    Changed, Unchanged, Allowed, Blocked, ReadOnly, EditorUnavailable, Succeeded, Failed, Cancelled,
    Superseded, Queued, Steered, ResumedQueue, Local, Rejected, Sending, Completed, Interrupted, ValidationError
}
internal enum SendDisabled
{
    None, ChangingChat, ResolvingRepository, ComposerHidden, Viewing, SessionEnded, ContextBusy,
    ContextUnavailable, NoTurnSession, UnsupportedAttachments, AttachmentsTooLarge, EmptyDraft,
    TurnActive, HistoryLoading, NoOwnership, OwnershipLost, HistoryNeedsCheck,
    SavingModel
}
internal enum ChatOwnership { None, Owned, ReadOnly, Lost }
internal enum ChatHistoryReadiness { None, Unavailable, Loading, Ready, NeedsCheck }
internal readonly record struct InteractionState(ChatOwnership Ownership, ChatHistoryReadiness History,
    bool CanSubmit, SendDisabled SendDisabled);
internal readonly record struct InteractionScope(Guid Selection, Guid? Action = null);
internal readonly record struct InteractionRecord(DateTimeOffset Utc, InteractionEvent Event, InteractionScope? Scope,
    InteractionOutcome? Outcome, InteractionState? State);

internal sealed class InteractionDiagnostics
{
    internal const string FileName = "desktop-interactions.jsonl";
    internal const int MaxBytes = 256 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private readonly Channel<InteractionRecord> pending = Channel.CreateBounded<InteractionRecord>(new BoundedChannelOptions(256)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite,
        AllowSynchronousContinuations = false
    });
    private readonly Task worker;

    // Resolve even the per-user path off the caller's thread.
    internal InteractionDiagnostics(Func<string> logRoot, int maxBytes = MaxBytes) =>
        worker = Task.Run(() => WriteAsync(logRoot, maxBytes));

    internal void Record(InteractionEvent kind, InteractionScope? scope, InteractionOutcome? outcome, InteractionState? state) =>
        pending.Writer.TryWrite(new(DateTimeOffset.UtcNow, kind, scope, outcome, state));

    // Only used by isolated tests; desktop shutdown does not wait for diagnostics I/O.
    internal Task CompleteAsync()
    {
        pending.Writer.TryComplete();
        return worker;
    }

    private async Task WriteAsync(Func<string> logRoot, int maxBytes)
    {
        while (await pending.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            // A bounded batch lets another desktop process acquire the file between writes.
            var batch = new List<InteractionRecord>(64);
            while (batch.Count < 64 && pending.Reader.TryRead(out var record)) batch.Add(record);
            try
            {
                var root = logRoot();
                if (!Path.IsPathFullyQualified(root)) continue;
                var directory = Path.Combine(root, "Cercano", "Diagnostics");
                var options = new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate, Access = FileAccess.Write, Share = FileShare.Read
                };
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
                else
                {
                    var owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    Directory.CreateDirectory(directory, owner | UnixFileMode.UserExecute);
                    options.UnixCreateMode = owner;
                }
                using var stream = new FileStream(Path.Combine(directory, FileName), options);
                stream.Seek(0, SeekOrigin.End);
                foreach (var item in batch)
                {
                    var line = JsonSerializer.SerializeToUtf8Bytes(item, Json);
                    if (line.Length >= maxBytes) continue;
                    if (stream.Position + line.Length + 1 > maxBytes)
                    {
                        stream.SetLength(0);
                        stream.Position = 0;
                    }
                    stream.Write(line);
                    stream.WriteByte((byte)'\n');
                }
            }
            catch (Exception) { /* Best effort: drop this batch, never report recursively. */ }
        }
    }
}

public sealed partial class WorkspaceViewModel
{
    internal InteractionDiagnostics? Diagnostics { get; init; }
    private Guid selectionScope = Guid.NewGuid();
    private (Guid Selection, InteractionState State)? lastInteractionState;
    private InteractionScope CurrentInteraction => new(selectionScope);
    private InteractionScope BeginInteraction() => Diagnostics == null ? default : new(selectionScope, Guid.NewGuid());

    private InteractionState SnapshotInteractionState()
    {
        var ownership = selected == null ? ChatOwnership.None
            : LostControl && selected.Id == OwnerId ? ChatOwnership.Lost
            : Owns(selected.Id) ? ChatOwnership.Owned : ChatOwnership.ReadOnly;
        var history = selected == null ? ChatHistoryReadiness.None
            : reading != null ? ChatHistoryReadiness.Loading
            : agent == null ? ChatHistoryReadiness.Unavailable
            : interrupted.Contains(selected.Id) ? ChatHistoryReadiness.NeedsCheck : ChatHistoryReadiness.Ready;
        return new(ownership, history, CanSubmit, SendBlock);
    }

    private void RecordInteraction(InteractionEvent kind, InteractionScope scope, InteractionOutcome? outcome = null,
        bool snapshot = false) => Diagnostics?.Record(kind, scope, outcome, snapshot ? SnapshotInteractionState() : null);

    private void RecordInteractionState()
    {
        if (Diagnostics == null) return;
        var state = SnapshotInteractionState();
        if (lastInteractionState == (selectionScope, state)) return;
        lastInteractionState = (selectionScope, state);
        Diagnostics.Record(InteractionEvent.ComposerState, CurrentInteraction, null, state);
    }

    // New chat markers contain no selection/action tokens or composer state.
    internal void RecordNewChat(InteractionEvent kind, InteractionOutcome? outcome = null) =>
        Diagnostics?.Record(kind, null, outcome, null);

    internal InteractionScope RecordShortcut(InteractionOutcome outcome)
    {
        var scope = BeginInteraction();
        RecordInteraction(InteractionEvent.ShortcutAttempt, scope, outcome, snapshot: true);
        return scope;
    }
}
