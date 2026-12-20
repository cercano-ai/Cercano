using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

partial class Workspace
{
    // Shared brushes update retained views, including inactive conversations.
    sealed class Swatch(string dark, string light)
    {
        public readonly SolidColorBrush Brush = new(Color.Parse(dark));
        public void Apply(bool daylight) => Brush.Color = Color.Parse(daylight ? light : dark);
    }

    // CLI internal/theme/{palette,builtins}.go plus desktop-specific surfaces.
    const string Deep = "Deep", Surface = "Surface", Line = "Line", Orange = "Primary",
        Gold = "Bright", Lime = "Accent", Cyan = "Info", Muted = "Muted", Navy = "UserBackground";
    static readonly Dictionary<string, Swatch> Palette = new()
    {
        [Deep] = new("#1A1A1A", "#FBF3E0"),
        [Surface] = new("#252525", "#F1E6CC"),
        [Line] = new("#434343", "#D8C7A0"),
        [Orange] = new("#EA8212", "#3B3020"),
        [Gold] = new("#FFB84D", "#7A4E0A"),
        [Lime] = new("#BDF000", "#1E7A3C"),
        [Cyan] = new("#00C8E8", "#1763A0"),
        [Muted] = new("#ACACAC", "#6F6A55"),
        [Navy] = new("#1F4163", "#E6D7B0"),
        ["Body"] = new("#F2E8D9", "#3B3020"),
        ["Strong"] = new("#FFFFFF", "#3B3020"),
        ["Error"] = new("#FF7878", "#B23A3A"),
        ["Warning"] = new("#FFD24D", "#9A2D00"),
        ["Success"] = new("#A9CE21", "#1E7A3C"),
        ["Attachment"] = new("#D9F4FF", "#174E7A"),
        ["Sidebar"] = new("#202020", "#F6EDD7"),
        ["Create"] = new("#392E22", "#EDE0BD"),
        ["Chat"] = new("#C8C8C8", "#544932"),
        ["Pin"] = new("#777777", "#827759"),
        ["Selected"] = new("#393939", "#E6D7B0"),
        ["Canvas"] = new("#121212", "#F8EFD9"),
        ["Transparent"] = new("Transparent", "Transparent")
    };
    static IBrush Ink(string role) => Palette[role].Brush;
    static bool isDaylight;
    internal static void SetDaylight(bool daylight)
    {
        isDaylight = daylight;
        Application.Current!.RequestedThemeVariant = daylight ? ThemeVariant.Light : ThemeVariant.Dark;
        foreach (var swatch in Palette.Values) swatch.Apply(daylight);
    }
}
