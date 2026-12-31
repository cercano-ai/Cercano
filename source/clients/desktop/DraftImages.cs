using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Google.Protobuf;

namespace Cercano.Desktop;

public sealed record DraftImage(int Index, SavedBlock Block, Action Preview)
{
    public string Marker => $"[image {Index}]";
    public void Open() => Preview();
}

public sealed partial class WorkspaceViewModel
{
    // Retain removed markers for native undo until send. Never recycle an index across drafts.
    private readonly Dictionary<string, Dictionary<int,DraftImage>> draftImages = new();
    internal void AttachmentFailed() => Status = "No images attached. Choose up to 16 local images (20 MiB each, 32 MiB total).";
    internal void PasteFailed() => Status = "Could not read the clipboard.";
    private int nextImage;
    public IReadOnlyList<DraftImage> Thumbnails { get; private set; } = [];
    public bool HasThumbnails => Thumbnails.Count != 0;
    private bool imagesTooLarge;

    [GeneratedRegex(@"\[image ([0-9]+)\]")]
    private static partial Regex MarkerPattern();

    // An image whose marker was deleted as a unit is detached: typing the same text
    // back is ordinary text. Native undo and redo restore the same string instance,
    // so remembering the state per instance tells them apart from retyping.
    private sealed class DetachedImages
    {
        public ImmutableHashSet<int> Now = [];
        public readonly ConditionalWeakTable<string, ImmutableHashSet<int>> ByText = new();
        // Every empty string is the same instance, so a deletion that emptied the draft is
        // remembered by the text it emptied, for as long as redo can repeat it.
        public readonly ConditionalWeakTable<string, ImmutableHashSet<int>> ByEmptiedText = new();
        public string Text = "", Previous = "";
        // Least recently removed first.
        public readonly List<int> Removed = [];
    }
    private readonly Dictionary<string, DetachedImages> detachedImages = new();

    private void TrackDetachedImages()
    {
        var id = Selected?.Id ?? "";
        if (!draftImages.ContainsKey(id))
        {
            detachedImages.Remove(id);
            return;
        }
        if (!detachedImages.TryGetValue(id, out var detached)) detachedImages[id] = detached = new();
        if (ReferenceEquals(detached.Text, Draft)) return;
        (detached.Previous, detached.Text) = (detached.Text, Draft);
        if (Draft.Length == 0)
        {
            if (detached.ByEmptiedText.TryGetValue(detached.Previous, out var emptied)) detached.Now = emptied;
        }
        else if (detached.ByText.TryGetValue(Draft, out var known)) detached.Now = known;
        else
        {
            detached.ByText.Add(Draft, detached.Now);
            // New text ends redo from the previous text.
            detached.ByEmptiedText.Remove(detached.Previous);
        }
    }

    /// Drops an image after its marker was deleted, unless another marker still references it.
    internal void DetachImage(DraftImage image)
    {
        if (Thumbnails.Contains(image) || !detachedImages.TryGetValue(Selected?.Id ?? "", out var detached)) return;
        detached.Now = detached.Now.Add(image.Index);
        if (Draft.Length != 0) detached.ByText.AddOrUpdate(Draft, detached.Now);
        else detached.ByEmptiedText.AddOrUpdate(detached.Previous, detached.Now);
    }

    /// Call before cutting or clearing a selection: if that empties the draft it is not a redo.
    internal void DeletingSelection()
    {
        if (detachedImages.TryGetValue(Selected?.Id ?? "", out var detached)) detached.ByEmptiedText.Remove(Draft);
    }

    private bool IsDetached(string id, int index) =>
        detachedImages.TryGetValue(id, out var detached) && detached.Now.Contains(index);

    private Dictionary<int, DraftImage>? AttachedImages(string id) => draftImages.GetValueOrDefault(id)?
        .Where(pair => !IsDetached(id, pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);

    /// The markers in the text that belong to one of the images, in text order.
    internal static IEnumerable<(int Start, int Length, DraftImage Image)> ImageMarkers(
        string? text, IReadOnlyList<DraftImage> images)
    {
        if (string.IsNullOrEmpty(text) || images.Count == 0) yield break;
        foreach (Match match in MarkerPattern().Matches(text))
            if (int.TryParse(match.Groups[1].Value, out var index) && images.FirstOrDefault(i => i.Index == index) is { } image)
                yield return (match.Index, match.Length, image);
    }

    internal string? RegisterImages(IReadOnlyList<SavedBlock> images)
    {
        if (Viewing || DraftHandoffPending || images.Count == 0) return null;
        var id = Selected?.Id ?? "";
        if (!draftImages.TryGetValue(id, out var registry)) draftImages[id] = registry = new();
        // Only images in the text use up the limit. Removed ones are kept for undo while they
        // fit, so the draft never holds more than it can send.
        var active = References().Select(pair => pair.Image.Index).ToHashSet();
        var added = images.Sum(i => (long)(i.Data?.Length ?? 0));
        if (active.Count + images.Count > 64 || images.Any(b => b.Data == null) ||
            active.Sum(i => (long)registry[i].Block.Data!.Length) + added > 32L << 20)
        {
            Status = "Draft image limit reached (64 images, 32 MiB total).";
            return null;
        }
        MakeRoom(id, registry, active, images.Count, added);
        var occupied = MarkerPattern().Matches(Draft).Select(m => int.TryParse(m.Groups[1].Value,out var n) ? n : 0).ToHashSet();
        List<string> markers = [];
        foreach (var block in images)
        {
            while (occupied.Contains(++nextImage)) { }
            var index = nextImage;
            var item = new DraftImage(index, block, () =>
            {
                if (Thumbnails.Any(i => i.Index == index)) SetPreviewImage(block);
            });
            registry.Add(index, item);
            markers.Add(item.Marker);
        }
        return string.Concat(markers);
    }

    /// Forgets the least recently removed images until the incoming ones fit.
    private void MakeRoom(string id, Dictionary<int, DraftImage> registry, HashSet<int> active, int count, long bytes)
    {
        var removed = detachedImages.GetValueOrDefault(id)?.Removed;
        foreach (var index in registry.Keys.Except(active).OrderBy(i => removed?.IndexOf(i) ?? -1).ToArray())
        {
            if (registry.Count + count <= 64 &&
                registry.Values.Sum(i => (long)i.Block.Data!.Length) + bytes <= 32L << 20) break;
            registry.Remove(index);
            removed?.Remove(index);
        }
    }

    private IEnumerable<(Match Match, DraftImage Image)> References()
    {
        var id = Selected?.Id ?? "";
        if (!draftImages.TryGetValue(id, out var registry)) yield break;
        foreach (Match match in MarkerPattern().Matches(Draft))
            if (int.TryParse(match.Groups[1].Value, out var index) && registry.TryGetValue(index,out var image) &&
                !IsDetached(id, index))
                yield return (match, image);
    }

    private void RefreshImages()
    {
        TrackDetachedImages();
        var items = References().Take(65).Select(pair => pair.Image).ToArray();
        imagesTooLarge = items.Length > 64 || items.Sum(i => (long)i.Block.Data!.Length) > 32L << 20;
        if (imagesTooLarge) Status = "Remove repeated image markers before sending.";
        if (items.SequenceEqual(Thumbnails)) return;
        var id = Selected?.Id ?? "";
        if (detachedImages.TryGetValue(id, out var detached))
            foreach (var image in Thumbnails.Except(items).Where(i => draftImages[id].ContainsKey(i.Index)))
            {
                detached.Removed.Remove(image.Index);
                detached.Removed.Add(image.Index);
            }
        if (Thumbnails.Any(i => ReferenceEquals(i.Block, PreviewImage)) && !items.Any(i => ReferenceEquals(i.Block, PreviewImage)))
            SetPreviewImage(null);
        Thumbnails = items;
        Changed(nameof(Thumbnails));
        Changed(nameof(HasThumbnails));
    }

    private (List<Agent.InlineImage> Images, List<SavedBlock>? Blocks) TakeImages()
    {
        var result = ProjectImages(Draft, References());
        draftImages.Remove(Selected?.Id ?? "");
        return result;
    }

    /// The draft images the current text references, keyed by marker index (for queueing).
    private Dictionary<int, DraftImage> ReferencedImages()
    {
        Dictionary<int, DraftImage> images = new();
        foreach (var (_, item) in References()) images[item.Index] = item;
        return images;
    }

    /// Projects a queued prompt with the images captured when it was queued.
    private static (List<Agent.InlineImage> Images, List<SavedBlock>? Blocks) ProjectImages(
        string text, IReadOnlyDictionary<int, DraftImage> registry) =>
        ProjectImages(text, MarkerPattern().Matches(text)
            .Select(m => (Match: m, Ok: int.TryParse(m.Groups[1].Value, out var n) && registry.ContainsKey(n), Index: n))
            .Where(r => r.Ok).Select(r => (r.Match, registry[r.Index])));

    private static (List<Agent.InlineImage> Images, List<SavedBlock>? Blocks) ProjectImages(
        string text, IEnumerable<(Match Match, DraftImage Image)> references)
    {
        List<Agent.InlineImage> images = [];
        List<SavedBlock> blocks = [];
        var offset = 0;
        foreach (var (match, item) in references)
        {
            if (match.Index > offset) blocks.Add(new(text[offset..match.Index], "text/plain", null));
            blocks.Add(item.Block);
            offset = match.Index + match.Length;
            if (!images.Any(i => i.Index == item.Index))
                images.Add(new() { Index = item.Index, MediaType = item.Block.MediaType, Data = ByteString.CopyFrom(item.Block.Data!) });
        }
        if (images.Count == 0) return (images, null);
        if (offset < text.Length) blocks.Add(new(text[offset..], "text/plain", null));
        return (images, blocks);
    }

    /// Restores a queued prompt's images to the selected draft so its markers resolve again.
    private void RestoreImages(IReadOnlyDictionary<int, DraftImage> images)
    {
        if (images.Count == 0) return;
        var id = Selected?.Id ?? "";
        if (!draftImages.TryGetValue(id, out var registry)) draftImages[id] = registry = new();
        MakeRoom(id, registry, References().Select(pair => pair.Image.Index).ToHashSet(), images.Count,
            images.Values.Sum(i => (long)i.Block.Data!.Length));
        foreach (var (index, item) in images) registry.TryAdd(index, item);
    }
}
