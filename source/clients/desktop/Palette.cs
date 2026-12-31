using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace Cercano.Desktop;

internal static class Palette
{
    internal static readonly string[] Names =
        ["cr4k3r_j4x", "phosphor", "synthwave", "daylight", "meadow", "dawnwave"];

    // Owned windows do not inherit their owner's resources, so every dialog copies the palette when it gets an owner.
    static Palette() => WindowBase.OwnerProperty.Changed.AddClassHandler<Window>((dialog, change) =>
    {
        if (change.NewValue is Window owner) CopyTo(owner, dialog);
    });

    internal static ResourceDictionary Dark => Create(false);
    internal static ResourceDictionary Daylight => Create(true);

    internal static void Apply(Window window, string name, Dictionary<string,string>? custom = null)
    {
        bool light = name is "daylight" or "meadow" or "dawnwave";
        var palette = name switch
        {
            "phosphor" => FromCli(light,
                bgDeep: "#0A0F0A", surface: "#11180F", borderDim: "#1F3A1F",
                primary: "#33FF33", bright: "#9CFF9C", dim: "#0E3A0E", accent: "#7CFF4D",
                info: "#33CFAF", muted: "#5C8C5C", success: "#6FCF6F", warn: "#CFCF4D", error: "#E86F6F",
                bufferCode: "#9CE0A0", bufferUserBg: "#11331A", bufferLink: "#33CFAF"),
            "synthwave" => FromCli(light,
                bgDeep: "#1A1033", surface: "#241640", borderDim: "#3A2A66",
                primary: "#FF6AD5", bright: "#FFC2F0", dim: "#4D2A66", accent: "#36E0E0",
                info: "#8A6AFF", muted: "#9B86C9", success: "#6FE0B0", warn: "#FFD24D", error: "#FF5C8A",
                bufferCode: "#C2A6FF", bufferUserBg: "#2E2057", bufferLink: "#36E0E0"),
            "daylight" => Daylight,
            "meadow" => FromCli(light,
                bgDeep: "#EDF6E9", surface: "#E0EED9", borderDim: "#C4DCB8",
                primary: "#14571A", bright: "#1F7A28", dim: "#B6D3AA", accent: "#3C7A1E",
                info: "#1A7A6E", muted: "#5F704F", success: "#2E7D32", warn: "#805E00", error: "#B23A3A",
                bufferCode: "#5A6A24", bufferUserBg: "#DAEAD1", bufferLink: "#1A7A6E"),
            "dawnwave" => FromCli(light,
                bgDeep: "#F7EEFA", surface: "#EEDFF5", borderDim: "#D9BFE7",
                primary: "#7A2A6A", bright: "#A62E80", dim: "#D2B6DE", accent: "#0B6D85",
                info: "#6A3FC0", muted: "#7A6685", success: "#2A6E50", warn: "#8A5600", error: "#C13060",
                bufferCode: "#7A46BE", bufferUserBg: "#ECD8F0", bufferLink: "#0B6D85"),
            _ => Dark,
        };

        if (custom != null)
        {
            string Get(string key, string fallback) => custom.GetValueOrDefault(key, fallback);
            var deep = Get("bg_deep", "#1A1A1A");
            var bg = Color.Parse(deep);
            light = bg.R * 299 + bg.G * 587 + bg.B * 114 >= 128000;
            palette = FromCli(light, deep, Get("surface", "#252525"), Get("border_dim", "#434343"),
                Get("primary", "#EA8212"), Get("bright", "#FFB84D"), Get("dim", "#8A5810"), Get("accent", "#BDF000"),
                Get("info", "#00C8E8"), Get("muted", "#767676"), Get("success", "#6FCF6F"), Get("warn", "#FFD24D"),
                Get("error", "#E84D4D"), Get("buffer_code", "#D9F4FF"), Get("buffer_user_bg", "#1F4163"),
                Get("buffer_link", "#2EA8BC"));
            palette["Selected"] = Brush(Get("selection_bg", "#58829E"));
            palette["TextControlSelectionHighlightColor"] = palette["Selected"];
        }

        // Trailing working line colors (CLI activity_* / spinner_* roles).
        var roles = ThemeRoles.Builtin(Names.Contains(name) ? name : Names[0]);
        foreach (var (role, key) in ActivityRoles.Concat(ChatBanner.Roles))
            palette[key] = Brush(custom?.GetValueOrDefault(role) ?? roles[role]);

        // Derived after custom overrides so the selected fill uses the active Sidebar and Cyan.
        DeriveSelection(palette);

        // All palettes supply the same keys, so switching replaces every override.
        foreach (var entry in palette)
            window.Resources[entry.Key] = entry.Value;
        window.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
        foreach (var owned in window.OwnedWindows) CopyTo(window, owned);
    }

    private static void CopyTo(Window owner, Window dialog)
    {
        // Without an applied palette, both windows use the application defaults.
        if (!owner.Resources.ContainsKey("Deep")) return;
        foreach (var key in Keys)
            if (owner.Resources.TryGetValue(key, out var value)) dialog.Resources[key] = value;
        dialog.RequestedThemeVariant = owner.RequestedThemeVariant;
        foreach (var owned in dialog.OwnedWindows) CopyTo(dialog, owned);
    }

    // Stop and destructive buttons: a true red on every theme. Error stays the theme's own text color, which can be pink.
    private static SolidColorBrush Danger(bool light) => Brush(light ? "#A50E0E" : "#DC2626");
    // Red text is too dim on dark backgrounds, so dark themes use white.
    private static SolidColorBrush DangerInk(bool light) => Brush(light ? "#A50E0E" : "#FFFFFF");

    internal static readonly (string Role, string Key)[] ActivityRoles =
    [
        ("activity_base", "ActivityBase"), ("activity_peak", "ActivityPeak"),
        ("spinner_base", "SpinnerBase"), ("spinner_peak", "SpinnerPeak"),
    ];

    // Declared after ActivityRoles: Create reads it, and static fields initialize in order.
    private static readonly object[] Keys = [.. Create(false).Keys];

    private static SolidColorBrush Brush(string color) => new(Color.Parse(color));

    private static Color Blend(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    // Selected chat row: the active palette's own Sidebar pulled toward its own Cyan (custom themes
    // included), so the fill follows the theme; "Lime" stays reserved for the attention pulse.
    // The pull backs off if needed so the selected title (Strong) keeps 4.5:1 contrast.
    private static void DeriveSelection(ResourceDictionary palette)
    {
        Color Of(string key) => ((ISolidColorBrush)palette[key]!).Color;
        var (sidebar, cyan, strong) = (Of("Sidebar"), Of("Cyan"), Of("Strong"));
        var t = 0.25;
        while (t > 0.1 && Contrast(strong, Blend(sidebar, cyan, t)) < 4.5) t -= 0.025;
        palette["SidebarSelected"] = new SolidColorBrush(Blend(sidebar, cyan, t));
    }

    private static double Contrast(Color a, Color b)
    {
        static double L(Color c)
        {
            static double C(byte v) { var s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
            return 0.2126 * C(c.R) + 0.7152 * C(c.G) + 0.0722 * C(c.B);
        }
        var (x, y) = (L(a), L(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    // Map the CLI roles in internal/theme/builtins.go to the desktop resource keys.
    private static ResourceDictionary FromCli(bool light,
        string bgDeep, string surface, string borderDim,
        string primary, string bright, string dim, string accent,
        string info, string muted, string success, string warn, string error,
        string bufferCode, string bufferUserBg, string bufferLink) => new()
    {
        ["TextControlPlaceholderForeground"] = light ? Brushes.Black : Brushes.White,
        ["Deep"] = Brush(bgDeep),
        ["Surface"] = Brush(surface),
        ["Line"] = Brush(borderDim),
        ["Orange"] = Brush(primary),
        ["Gold"] = Brush(bright),
        ["Lime"] = Brush(accent),
        ["Cyan"] = Brush(info),
        ["Muted"] = Brush(muted),
        ["Navy"] = Brush(bufferUserBg),
        ["Body"] = Brush(light ? primary : bright),
        ["Strong"] = Brush(light ? primary : bright),
        ["Error"] = Brush(error),
        ["Danger"] = Danger(light),
        ["DangerInk"] = DangerInk(light),
        ["Warning"] = Brush(warn),
        ["Success"] = Brush(success),
        ["Attachment"] = Brush(bufferCode),
        ["InlineCode"] = Brush(bufferCode),
        ["Link"] = Brush(bufferLink),
        ["Sidebar"] = Brush(surface),
        ["Create"] = Brush(dim),
        ["Chat"] = Brush(light ? primary : bufferCode),
        ["Pin"] = Brush(muted),
        ["Selected"] = Brush("#58829E"), // SelectionBg is shared by these CLI palettes.
        // Text selection highlight (SelectableTextBlock/TextBox SelectionBrush in Fluent).
        ["TextControlSelectionHighlightColor"] = Brush("#58829E"),
        // Hovered (not active) chat: a lighter step toward the selected fill.
        ["SidebarHover"] = new SolidColorBrush(Blend(Color.Parse(surface), Color.Parse(borderDim), light ? 0.28 : 0.3)),
        ["Canvas"] = Brush(bgDeep),
        // Primary action button hover (ActionButtonStyles.axaml): solid primary with background-colored ink.
        ["ApproveHover"] = Brush(primary),
        ["ApproveHoverInk"] = Brush(bgDeep),
    };

    private static ResourceDictionary Create(bool daylight)
    {
        var roles = ThemeRoles.Builtin(daylight ? "daylight" : Names[0]);
        var dictionary = new ResourceDictionary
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
            ["Danger"] = Danger(daylight),
            ["DangerInk"] = DangerInk(daylight),
            ["Warning"] = Brush(daylight ? "#9A2D00" : "#FFD24D"),
            ["Success"] = Brush(daylight ? "#1E7A3C" : "#A9CE21"),
            ["Attachment"] = Brush(daylight ? "#174E7A" : "#D9F4FF"),
            // Markdown prose colors from the approved study palette.go:
            // buffer_link (muted cyan) and buffer_code (muted lavender).
            ["InlineCode"] = Brush(daylight ? "#174E7A" : "#B7A6E0"),
            ["Link"] = Brush(daylight ? "#1763A0" : "#2EA8BC"),
            ["Sidebar"] = Brush(daylight ? "#F6EDD7" : "#202020"),
            ["Create"] = Brush(daylight ? "#EDE0BD" : "#392E22"),
            ["Chat"] = Brush(daylight ? "#544932" : "#C8C8C8"),
            ["Pin"] = Brush(daylight ? "#827759" : "#777777"),
            ["Selected"] = Brush(daylight ? "#E6D7B0" : "#393939"),
            // Text selection highlight (SelectableTextBlock/TextBox SelectionBrush in Fluent).
            ["TextControlSelectionHighlightColor"] = Brush(daylight ? "#E6D7B0" : "#393939"),
            ["SidebarHover"] = Brush(daylight ? "#F0E5C9" : "#282A2C"),
            ["Canvas"] = Brush(daylight ? "#F8EFD9" : "#121212"),
            // Primary action button hover: daylight's Orange is dark brown ink, so both
            // variants use the solid orange fill with dark text instead.
            ["ApproveHover"] = Brush("#EA8212"),
            ["ApproveHoverInk"] = Brush("#1A1A1A"),
        };
        foreach (var (role, key) in ActivityRoles.Concat(ChatBanner.Roles)) dictionary[key] = Brush(roles[role]);
        DeriveSelection(dictionary); // Sidebar design B: rounded fill behind the selected chat.
        return dictionary;
    }
}
