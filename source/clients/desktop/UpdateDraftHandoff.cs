using System.Text.Json;

namespace Cercano.Desktop;

internal sealed record DraftTarget(string Store, string Host, string Conversation, string Epoch);
internal sealed record HandoffImage(int Index, SavedBlock Block);
internal sealed record HandoffPrompt(string Text, HandoffImage[] Images);
internal sealed record HandoffChat(string Id, string Text, HandoffImage[] Images, HandoffPrompt[] Queue);
internal sealed record UpdateChatSelection(string Owner, string? Viewed);

// The existing, per-launch --dev-host selection locates the handoff. No new
// arguments or environment values are needed, and ordinary launches do not scan
// for drafts. The file is published only after the opener accepts the launch.
internal static class UpdateDraftHandoff
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    // Chat remains the owner ID for compatibility with existing handoffs.
    private sealed record Envelope(int Version, DraftTarget Target, string Chat, HandoffChat[] Drafts, string? ViewedChat);
    private static string PathFor(string selection) => selection + ".drafts";

    internal sealed class Pending : IDisposable
    {
        private readonly string path;
        private string? temporary;

        internal Pending(string selection, DraftTarget target, string chat, HandoffChat[] drafts, string? viewedChat)
        {
            path = PathFor(selection);
            if (viewedChat == chat) viewedChat = null;
            if (drafts.Length == 0 && viewedChat == null) return;
            if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            var staging = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                using var stream = new FileStream(staging, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = Private
                });
                temporary = staging;
                JsonSerializer.Serialize(stream, new Envelope(1, target, chat, drafts, viewedChat));
                stream.Flush(flushToDisk: true);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void Publish()
        {
            if (temporary == null) return;
            File.Move(temporary, path);
            temporary = null;
        }

        public void Dispose()
        {
            if (temporary == null) return;
            File.Delete(temporary);
            temporary = null;
        }
    }

    // Keep the file on read, scope or import failure. An explicit re-launch with
    // the same selection can retry even if the restart environment was cleared.
    internal static UpdateChatSelection? Restore(string selection, DraftTarget target, string? expectedChat,
        Func<HandoffChat[], bool> import)
    {
        if (OperatingSystem.IsWindows()) return null;
        var path = PathFor(selection);
        FileStream stream;
        try
        {
            if (new FileInfo(path).LinkTarget != null || File.GetUnixFileMode(path) != Private)
                throw new InvalidDataException();
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        using (stream)
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(stream);
            if (envelope is not { Version: 1, Chat.Length: > 0, Drafts: { } drafts } || envelope.Target != target ||
                (expectedChat != null && expectedChat != envelope.Chat) || !import(drafts))
                throw new InvalidDataException();
            File.Delete(path);
            return new(envelope.Chat, envelope.ViewedChat);
        }
    }
}

public sealed partial class WorkspaceViewModel
{
    public bool DraftHandoffPending { get; private set; }
    private int pendingDraftInputs;

    internal IDisposable BeginDraftInput()
    {
        pendingDraftInputs++;
        return new DraftInput(this);
    }

    private sealed class DraftInput(WorkspaceViewModel model) : IDisposable
    {
        public void Dispose() => model.pendingDraftInputs--;
    }

    internal void ReportDraftRestoreFailure() => UpdateStatus = Status =
        "Could not restore unsent drafts. The local handoff was kept.";

    internal HandoffChat[] CaptureUpdateDrafts()
    {
        if (pendingDraftInputs != 0) throw new InvalidOperationException();
        DraftHandoffPending = true;
        Changed(nameof(DraftHandoffPending));
        return drafts.Keys.Union(draftImages.Keys).Union(queues.Keys).Select(id => new HandoffChat(id,
            drafts.GetValueOrDefault(id, ""), SaveImages(draftImages.GetValueOrDefault(id)),
            queues.TryGetValue(id, out var queue) ? queue.Select(p => new HandoffPrompt(p.Text, SaveImages(p.Images))).ToArray() : []))
            .Where(chat => chat.Text.Length != 0 || chat.Images.Length != 0 || chat.Queue.Length != 0).ToArray();

        static HandoffImage[] SaveImages(IReadOnlyDictionary<int, DraftImage>? images) =>
            images?.Values.Select(image => new HandoffImage(image.Index, image.Block)).ToArray() ?? [];
    }

    private void UnlockUpdateDrafts()
    {
        if (!DraftHandoffPending) return;
        DraftHandoffPending = false;
        Changed(nameof(DraftHandoffPending));
    }

    internal bool ImportUpdateDrafts(HandoffChat[] snapshot)
    {
        // Prepare everything before mutating the editor. Never overwrite a draft
        // that was entered while the replacement was connecting.
        var prepared = new Dictionary<string, (string Text, Dictionary<int, DraftImage> Images, List<QueuedPrompt> Queue)>();
        var maxImage = nextImage;
        foreach (var chat in snapshot)
        {
            if (chat?.Id == null || chat.Text == null || chat.Images == null || chat.Queue == null ||
                drafts.GetValueOrDefault(chat.Id, "").Length != 0 || draftImages.ContainsKey(chat.Id) || queues.ContainsKey(chat.Id))
                return false;
            if (!prepared.TryAdd(chat.Id, (chat.Text, Restore(chat.Id, chat.Images), chat.Queue.Select(prompt =>
                new QueuedPrompt(prompt?.Text ?? throw new InvalidDataException(), Restore(chat.Id, prompt.Images), default,
                    HeldForSubmit: true)).ToList()))) return false;
        }
        foreach (var (id, draft) in prepared)
        {
            drafts[id] = draft.Text;
            if (draft.Images.Count != 0) draftImages[id] = draft.Images;
            if (draft.Queue.Count != 0) queues[id] = draft.Queue;
        }
        nextImage = maxImage;
        RefreshImages();
        Changed(nameof(Draft));
        UpdateActions();
        return true;

        Dictionary<int, DraftImage> Restore(string id, HandoffImage[] images)
        {
            if (images == null) throw new InvalidDataException();
            var registry = new Dictionary<int, DraftImage>();
            foreach (var image in images)
            {
                if (image is not { Index: > 0 and < int.MaxValue, Block: { Data: not null, MediaType: not null, Text: not null } block } ||
                    !registry.TryAdd(image.Index, new DraftImage(image.Index, block, () =>
                    {
                        if ((Selected?.Id ?? "") == id && Thumbnails.Any(item => item.Index == image.Index)) SetPreviewImage(block);
                    }))) throw new InvalidDataException();
                maxImage = Math.Max(maxImage, image.Index);
            }
            return registry;
        }
    }
}
