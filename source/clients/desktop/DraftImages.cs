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

    internal string? RegisterImages(IReadOnlyList<SavedBlock> images)
    {
        if (Viewing || images.Count == 0) return null;
        var id = Selected?.Id ?? "";
        if (!draftImages.TryGetValue(id, out var registry)) draftImages[id] = registry = new();
        if (registry.Count + images.Count > 64 || images.Any(b => b.Data == null) ||
            registry.Values.Sum(i => (long)i.Block.Data!.Length) + images.Sum(i => (long)i.Data!.Length) > 32L << 20)
        {
            Status = "Draft image limit reached (32 MiB including undo history).";
            return null;
        }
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

    private IEnumerable<(Match Match, DraftImage Image)> References()
    {
        if (!draftImages.TryGetValue(Selected?.Id ?? "", out var registry)) yield break;
        foreach (Match match in MarkerPattern().Matches(Draft))
            if (int.TryParse(match.Groups[1].Value, out var index) && registry.TryGetValue(index,out var image))
                yield return (match, image);
    }

    private void RefreshImages()
    {
        var items = References().Take(65).Select(pair => pair.Image).ToArray();
        imagesTooLarge = items.Length > 64 || items.Sum(i => (long)i.Block.Data!.Length) > 32L << 20;
        if (imagesTooLarge) Status = "Remove repeated image markers before sending.";
        if (items.SequenceEqual(Thumbnails)) return;
        if (Thumbnails.Any(i => ReferenceEquals(i.Block, PreviewImage)) && !items.Any(i => ReferenceEquals(i.Block, PreviewImage)))
            SetPreviewImage(null);
        Thumbnails = items;
        Changed(nameof(Thumbnails));
        Changed(nameof(HasThumbnails));
    }

    private (List<Agent.InlineImage> Images, List<SavedBlock>? Blocks) TakeImages()
    {
        List<Agent.InlineImage> images = [];
        List<SavedBlock> blocks = [];
        var offset = 0;
        foreach (var (match, item) in References())
        {
            if (match.Index > offset) blocks.Add(new(Draft[offset..match.Index], "text/plain", null));
            blocks.Add(item.Block);
            offset = match.Index + match.Length;
            if (!images.Any(i => i.Index == item.Index))
                images.Add(new() { Index = item.Index, MediaType = item.Block.MediaType, Data = ByteString.CopyFrom(item.Block.Data!) });
        }
        draftImages.Remove(Selected?.Id ?? "");
        if (images.Count == 0) return (images, null);
        if (offset < Draft.Length) blocks.Add(new(Draft[offset..], "text/plain", null));
        return (images, blocks);
    }
}
