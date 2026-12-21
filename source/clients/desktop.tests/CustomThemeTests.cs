using System.Text;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class CustomThemeTests : IDisposable
{
    private const string Name = "fixture";
    private const string FileName = Name + ".yaml";
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, $"custom-theme-tests-{Guid.NewGuid():N}");
    private readonly string _themeDirectory;
    private readonly CustomThemes _themes;

    public CustomThemeTests()
    {
        _themeDirectory = Path.Combine(_root, "themes");
        Directory.CreateDirectory(_themeDirectory);
        _themes = new CustomThemes(_themeDirectory);
    }

    [Theory]
    [InlineData("daylight")]
    [InlineData("CR4K3R_J4X")]
    [InlineData("../outside")]
    public void DeleteRejectsReservedAndEscapingNames(string name)
    {
        Assert.Throws<InvalidDataException>(() => _themes.Delete(name));
    }

    [Fact]
    public void ImportReplacesSameNameAutomatically()
    {
        Assert.Equal(Name, _themes.Import(FileName, ThemeYaml("#123456")));
        Assert.Equal("#123456", _themes.Read(Name)["primary"]);

        Assert.Equal(Name, _themes.Import(FileName, ThemeYaml("#654321")));

        Assert.Equal(Path.Combine(_themeDirectory, FileName), Assert.Single(Directory.GetFiles(_themeDirectory)));
        var colors = new CustomThemes(_themeDirectory).Read(Name);
        Assert.Equal("#654321", colors["primary"]);
        Assert.Equal("#101010", colors["bg_deep"]);
        Assert.Equal("#234567", colors["buffer_code"]);
    }

    [Fact]
    public void ImportRejectsMalformedYamlWithoutReplacingExistingTheme()
    {
        _themes.Import(FileName, ThemeYaml("#123456"));
        var path = Path.Combine(_themeDirectory, FileName);
        var original = File.ReadAllBytes(path);
        var malformed = Encoding.UTF8.GetBytes("colors:\n  primary: [\n");

        Assert.Throws<InvalidDataException>(() => _themes.Import(FileName, malformed));

        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal("#123456", _themes.Read(Name)["primary"]);
    }

    [Fact]
    public void ImportRejectsTraversalWithoutChangingExistingFiles()
    {
        _themes.Import(FileName, ThemeYaml("#123456"));
        var path = Path.Combine(_themeDirectory, FileName);
        var original = File.ReadAllBytes(path);
        // Keep the parent-path target inside the test's own temporary directory.
        var parentPath = Path.Combine(_root, FileName);
        var sentinel = ThemeYaml("#111111");
        File.WriteAllBytes(parentPath, sentinel);

        Assert.Throws<InvalidDataException>(() =>
            _themes.Import(Path.Combine("..", FileName), ThemeYaml("#654321")));

        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(sentinel, File.ReadAllBytes(parentPath));
    }

    private static byte[] ThemeYaml(string primary) => Encoding.UTF8.GetBytes($"""
        colors:
          bg_deep: "#101010"
          primary: "{primary}"
          buffer_code: "#234567"
        """);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
