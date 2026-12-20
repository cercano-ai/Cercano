using Avalonia.Controls;
using Avalonia.Media;

namespace Cercano.Desktop;

internal static class Palette
{
    internal static ResourceDictionary Dark => Create(false);
    internal static ResourceDictionary Daylight => Create(true);

    private static ResourceDictionary Create(bool daylight)
    {
        static SolidColorBrush Brush(string color) => new(Color.Parse(color));
        return new ResourceDictionary
        {
            ["TextControlPlaceholderForeground"] = daylight ? Brushes.Black : Brushes.White,
            ["Deep"] = Brush(daylight ? "#FBF3E0" : "#1A1A1A"),
            ["Surface"] = Brush(daylight ? "#F1E6CC" : "#252525"),
            ["Line"] = Brush(daylight ? "#D8C7A0" : "#434343"),
            ["Orange"] = Brush(daylight ? "#3B3020" : "#EA8212"),
            ["Gold"] = Brush(daylight ? "#7A4E0A" : "#FFB84D"),
            ["Lime"] = Brush(daylight ? "#1E7A3C" : "#BDF000"),
            ["Cyan"] = Brush(daylight ? "#1763A0" : "#00C8E8"),
            ["Muted"] = Brush(daylight ? "#6F6A55" : "#ACACAC"),
            ["Navy"] = Brush(daylight ? "#E6D7B0" : "#1F4163"),
            ["Body"] = Brush(daylight ? "#3B3020" : "#F2E8D9"),
            ["Strong"] = Brush(daylight ? "#3B3020" : "#FFFFFF"),
            ["Error"] = Brush(daylight ? "#B23A3A" : "#FF7878"),
            ["Warning"] = Brush(daylight ? "#9A2D00" : "#FFD24D"),
            ["Success"] = Brush(daylight ? "#1E7A3C" : "#A9CE21"),
            ["Attachment"] = Brush(daylight ? "#174E7A" : "#D9F4FF"),
            ["Sidebar"] = Brush(daylight ? "#F6EDD7" : "#202020"),
            ["Create"] = Brush(daylight ? "#EDE0BD" : "#392E22"),
            ["Chat"] = Brush(daylight ? "#544932" : "#C8C8C8"),
            ["Pin"] = Brush(daylight ? "#827759" : "#777777"),
            ["Selected"] = Brush(daylight ? "#E6D7B0" : "#393939"),
            ["Canvas"] = Brush(daylight ? "#F8EFD9" : "#121212"),
        };
    }
}
