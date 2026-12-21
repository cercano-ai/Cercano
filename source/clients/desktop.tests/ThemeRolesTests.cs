using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class ThemeRolesTests
{
    // Canonical keys from cli/internal/theme/serialize.go (no read-only aliases).
    private static readonly string[] CanonicalRoles =
    [
        "accent", "activity_base", "activity_peak", "bg_deep", "border", "border_dim", "bright",
        "buffer_code", "buffer_error", "buffer_lime", "buffer_link", "buffer_user_bg", "bypass_text",
        "code_block_bg", "dim", "error", "info", "meter_label_on_fill", "muted", "primary",
        "selection_bg", "selection_caret", "spinner_base", "spinner_peak", "success", "surface",
        "warn", "wordmark_peak",
    ];

    [Theory]
    [InlineData("cr4k3r_j4x", "#1a1a1a", "#b7a6e0", "#e84d4d")]
    [InlineData("phosphor", "#0a0f0a", "#9ce0a0", "#ffb84d")]
    [InlineData("synthwave", "#1a1033", "#c2a6ff", "#ffc2f0")]
    [InlineData("daylight", "#fbf3e0", "#174e7a", "#c2410c")]
    [InlineData("meadow", "#edf6e9", "#5a6a24", "#8a00c2")]
    [InlineData("dawnwave", "#f7eefa", "#7a46be", "#8a00c2")]
    public void BuiltinReturnsAllCanonicalRolesInCliHexFormat(
        string name, string background, string bufferCode, string selectionCaret)
    {
        var roles = ThemeRoles.Builtin(name);

        Assert.Equal(CanonicalRoles, roles.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.All(roles.Values, color => Assert.Matches(@"\A#[0-9a-f]{6}\z", color));
        Assert.Equal(background, roles["bg_deep"]);
        Assert.Equal(bufferCode, roles["buffer_code"]);
        Assert.Equal(selectionCaret, roles["selection_caret"]);
    }

    [Theory]
    [InlineData("cr4k3r_j4x")]
    [InlineData("phosphor")]
    [InlineData("synthwave")]
    [InlineData("daylight")]
    [InlineData("meadow")]
    [InlineData("dawnwave")]
    public void BuiltinReturnsAnIndependentDictionary(string name)
    {
        var first = ThemeRoles.Builtin(name);
        var second = ThemeRoles.Builtin(name);
        var original = first["primary"];

        first["primary"] = "#123456";
        first.Remove("bg_deep");

        Assert.NotSame(first, second);
        Assert.Equal(original, second["primary"]);
        Assert.Equal(CanonicalRoles.Length, second.Count);
        Assert.Equal(original, ThemeRoles.Builtin(name)["primary"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-theme")]
    [InlineData("DAYLIGHT")]
    public void BuiltinRejectsNamesOutsideTheCanonicalRegistry(string name)
    {
        var error = Assert.Throws<ArgumentException>(() => { ThemeRoles.Builtin(name); });
        Assert.Equal("name", error.ParamName);
    }
}
