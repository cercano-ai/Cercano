using System.Buffers.Text;
using System.Text.Json;

namespace Cercano.Desktop;

public sealed record SavedBlock(string Text, string MediaType, byte[]? Data);

/// <summary>Reads displayable text and inline image bytes from a saved turn, in block order.</summary>
public static class SavedBlocks
{
    private const int ImageBudget = 32 * 1024 * 1024;
    private static readonly SavedBlock UnavailableImage = new("[Image unavailable]", "text/plain", null);
    private static readonly SavedBlock OversizeImage = new("[Image exceeds saved turn limit]", "text/plain", null);

    public static IReadOnlyList<SavedBlock> Read(global::Agent.PersistedTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        if (!string.IsNullOrWhiteSpace(turn.ContentJson))
        {
            try
            {
                using var document = JsonDocument.Parse(turn.ContentJson);
                if (document.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var blocks = new List<SavedBlock>();
                    var remaining = ImageBudget;
                    foreach (var block in document.RootElement.EnumerateArray())
                    {
                        switch (StringProperty(block, "type"))
                        {
                            case "text" when StringProperty(block, "text") is { Length: > 0 } text:
                                blocks.Add(new(text, "text/plain", null));
                                break;
                            case "image":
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

        var encoded = StringProperty(block, "image_data");
        if (encoded is null || !Base64.IsValid(encoded.AsSpan(), out var length) || length == 0)
            return UnavailableImage;

        // Check the exact decoded size, including padding, before allocating the byte buffer.
        if (length > remaining)
            return OversizeImage;

        var data = new byte[length];
        if (!Convert.TryFromBase64Chars(encoded.AsSpan(), data, out var written) || written != length)
            return UnavailableImage;

        remaining -= length;
        return new("", mediaType, data);
    }

    private static string? StringProperty(JsonElement block, string name)
    {
        try
        {
            return block.ValueKind == JsonValueKind.Object && block.TryGetProperty(name, out var property)
                && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
        }
        catch (InvalidOperationException)
        {
            // The JSON token can contain an unpaired escaped surrogate.
            return null;
        }
    }
}
