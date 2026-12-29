using System.Buffers.Text;
using System.Text.Json;

namespace Cercano.Desktop;

public sealed record SavedBlock(string Text, string MediaType, byte[]? Data);

/// <summary>Reads displayable text and inline image bytes from a saved turn, in block order.</summary>
public static class SavedBlocks
{
    private const int ImageBudget = 32 * 1024 * 1024;
    private static readonly SavedBlock UnavailableImage = new("[Image unavailable]", "text/plain", null);
    private static readonly SavedBlock MalformedImage = new("[Image has malformed base64]", "text/plain", null);
    private static readonly SavedBlock OversizeImage = new("[Image exceeds saved turn limit]", "text/plain", null);

    internal static bool IsImagePlaceholder(SavedBlock block) =>
        NeedsReplacement(block) || ReferenceEquals(block, OversizeImage);

    internal static bool NeedsReplacement(SavedBlock block) =>
        ReferenceEquals(block, UnavailableImage) || ReferenceEquals(block, MalformedImage);

    public static IReadOnlyList<SavedBlock> Read(global::Agent.PersistedTurn turn) => Read(turn, out _);

    internal static IReadOnlyList<SavedBlock> Read(global::Agent.PersistedTurn turn, out bool hasImageBlocks) =>
        Read(turn, out hasImageBlocks, null);

    /// <summary>
    /// Like <see cref="Read(global::Agent.PersistedTurn, out bool)"/>, but images that follow a
    /// tool_result block (the server's [tool_result{tool_use_id}, image…] shape) are tool output,
    /// not part of the turn: they go to <paramref name="toolImages"/> under that tool_use_id and
    /// never into the returned blocks. Images after a tool_result without an id are dropped.
    /// A text block ends the run. <paramref name="hasImageBlocks"/> counts only kept images.
    /// </summary>
    internal static IReadOnlyList<SavedBlock> Read(global::Agent.PersistedTurn turn, out bool hasImageBlocks,
        Dictionary<string, List<SavedBlock>>? toolImages)
    {
        ArgumentNullException.ThrowIfNull(turn);
        hasImageBlocks = false;
        if (!string.IsNullOrWhiteSpace(turn.ContentJson))
        {
            try
            {
                using var document = JsonDocument.Parse(turn.ContentJson);
                if (document.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var blocks = new List<SavedBlock>();
                    var remaining = ImageBudget;
                    // Inside a tool result run: the owning tool_use_id ("" when absent).
                    string? result = null;
                    foreach (var block in document.RootElement.EnumerateArray())
                    {
                        switch (StringProperty(block, "type"))
                        {
                            case "text" when StringProperty(block, "text") is { Length: > 0 } text:
                                result = null;
                                blocks.Add(new(text, "text/plain", null));
                                break;
                            case "tool_result" when toolImages != null:
                                result = StringProperty(block, "tool_use_id") ?? "";
                                break;
                            case "image" when result != null:
                                var image = ReadImage(block, ref remaining);
                                if (result.Length == 0) break;
                                if (!toolImages!.TryGetValue(result, out var list)) toolImages[result] = list = [];
                                list.Add(image);
                                break;
                            case "image":
                                hasImageBlocks = true;
                                blocks.Add(ReadImage(block, ref remaining));
                                break;
                        }
                    }

                    if (blocks.Count > 0)
                        return blocks.AsReadOnly();
                }
            }
            catch (JsonException)
            {
                // Only the separate flat display field is safe to use as a fallback.
            }
        }

        return turn.Content.Length == 0 ? [] : [new(turn.Content, "text/plain", null)];
    }

    private static SavedBlock ReadImage(JsonElement block, ref int remaining)
    {
        // Only supported raster types are surfaced. URL-only blocks never trigger I/O.
        var mediaType = StringProperty(block, "media_type")?.ToLowerInvariant();
        if (mediaType is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp"))
            return UnavailableImage;

        if (!block.TryGetProperty("image_data", out var payload) || payload.ValueKind != JsonValueKind.String)
            return UnavailableImage;

        var encoded = ReadString(payload);
        if (encoded is null || !Base64.IsValid(encoded.AsSpan(), out var length))
            return MalformedImage;
        if (length == 0)
            return UnavailableImage;

        // Check the exact decoded size, including padding, before allocating the byte buffer.
        if (length > remaining)
            return OversizeImage;

        var data = new byte[length];
        if (!Convert.TryFromBase64Chars(encoded.AsSpan(), data, out var written) || written != length)
            return MalformedImage;

        remaining -= length;
        return new("", mediaType, data);
    }

    private static string? StringProperty(JsonElement block, string name) =>
        block.ValueKind == JsonValueKind.Object && block.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String ? ReadString(property) : null;

    private static string? ReadString(JsonElement property)
    {
        try
        {
            return property.GetString();
        }
        catch (InvalidOperationException)
        {
            // The JSON token can contain an unpaired escaped surrogate.
            return null;
        }
    }
}
