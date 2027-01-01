using Avalonia.Controls;
using Avalonia.Media;

namespace Cercano.Desktop;

/// Approved desktop chat typography, shared by conversational user and assistant prose in
/// the main chat and sub-agent Progress / Saved messages. Sizes are Avalonia logical pixels,
/// so the window zoom transform scales them. Code, inline code, tool rows and labels keep Menlo.
internal static class ChatTypography
{
    public const string PrimaryName = "Avenir Next";
    // Tried in order when Avenir Next is unavailable. ".SF NS" resolves macOS's proportional SF face;
    // a missing name must never leave chat prose on the app's Menlo default.
    public const string FallbackNames = ".SF NS, Segoe UI, Helvetica Neue, Arial";
    public static readonly FontFamily Prose = new($"{PrimaryName}, {FallbackNames}");
    public const double Size = 17, LineHeight = 26;
    // Inline code spans keep their previous Menlo size inside the larger prose.
    public const double CodeSize = 16;
    // Variable fallback faces (SF) render regular under Skia unless the weight axis is set.
    public static readonly FontVariationSettings Bold = FontVariationSettings.Parse("wght=700");

    public static void Apply(TextBlock text)
    {
        text.FontFamily = Prose;
        text.FontSize = Size;
        text.LineHeight = LineHeight;
    }
}
