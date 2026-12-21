using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Xunit;
using NavIcon = Avalonia.Controls.Shapes.Path;

namespace Cercano.Desktop.WindowTests;

public class VisualCaptureTests
{
    private static readonly (string Label, string FileStem)[] Pages =
    [
        ("General", "general"),
        ("Cloud accounts", "cloud-accounts"),
        ("Routing", "routing"),
        ("Runtime", "runtime"),
        ("Local models", "local-models"),
        ("MCP", "mcp"),
        ("Appearance", "appearance"),
        ("Token metrics", "token-metrics"),
        ("Context", "context")
    ];

    public static bool CaptureEnabled => Environment.GetEnvironmentVariable("CERCANO_CAPTURE_VISUALS") == "1";

    [AvaloniaFact(Skip = "Set CERCANO_CAPTURE_VISUALS=1 to write headless capture PNGs.", SkipUnless = nameof(CaptureEnabled))]
    public void CaptureWorkspaceAndSettings()
    {
        // Test binaries run from bin/<configuration>/<framework>; keep captures beside those directories.
        var output = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "visual"));
        var settingsOutput = Directory.CreateDirectory(Path.Combine(output, "settings")).FullName;
        var isolation = Directory.CreateTempSubdirectory("cercano-visual-");
        try
        {
            var preferences = Path.Combine(isolation.FullName, "appearance.json");
            var themes = new CustomThemes(isolation.CreateSubdirectory("themes").FullName);
            foreach (var daylight in new[] { false, true })
            {
                // No desktop lifetime or agent session is started by this test.
                var window = new MainWindow { Width = 1440, Height = 860, DataContext = new WorkspaceViewModel() };
                try
                {
                    window.LoadAppearance(preferences, daylight: daylight, customThemes: themes);
                    window.Show();
                    Assert.True(Named<Grid>(window, "WorkspaceGrid").IsEffectivelyVisible);
                    Save(window, Path.Combine(output, daylight ? "daylight.png" : "workspace.png"));

                    Click(window, Named<Button>(window, "SettingsButton"));
                    var menu = Named<StackPanel>(window, "SettingsMenu");
                    var title = Named<TextBlock>(window, "SettingsTitle");
                    var back = Named<Button>(window, "BackButton");
                    var pageHost = Named<Grid>(window, "PageHost");
                    Assert.True(title.IsEffectivelyVisible);
                    Assert.Same(title.Parent, back.Parent);
                    Assert.Equal(new[] { "WORKSPACE", "INFERENCE", "INTEGRATIONS", "INTERFACE", "INSPECTION" },
                        menu.Children.OfType<TextBlock>().Select(group => group.Text));
                    var buttons = menu.Children.OfType<Button>().ToArray();
                    Assert.Equal(Pages.Select(page => page.Label), buttons.Select(button => Assert.IsType<string>(button.Content)));
                    var suffix = daylight ? "-daylight.png" : ".png";
                    foreach (var (label, fileStem) in Pages)
                    {
                        var item = Assert.Single(buttons, b => Equals(b.Content, label));
                        Click(window, item);
                        Assert.Equal($"Settings  /  {label}", title.Text);
                        Assert.Same(item, Assert.Single(buttons, b => b.Classes.Contains("active")));
                        Assert.Equal(Color.Parse(daylight ? "#E6D7B0" : "#393939"),
                            Assert.IsAssignableFrom<ISolidColorBrush>(item.Background).Color);
                        var icon = Assert.Single(item.GetVisualDescendants().OfType<NavIcon>());
                        Assert.NotNull(icon.Data);
                        Assert.Equal(Color.Parse(daylight ? "#7A4E0A" : "#FFB84D"),
                            Assert.IsAssignableFrom<ISolidColorBrush>(icon.Stroke).Color);
                        Assert.Single(pageHost.Children, page => page.IsEffectivelyVisible);
                        Save(window, Path.Combine(settingsOutput, fileStem + suffix));
                    }
                    Click(window, back);
                    Assert.False(title.IsEffectivelyVisible);
                    Assert.False(back.IsEffectivelyVisible);
                    Assert.True(Named<Grid>(window, "WorkspaceGrid").IsEffectivelyVisible);
                }
                finally { window.Close(); }
            }
        }
        finally { isolation.Delete(recursive: true); }
    }

    private static T Named<T>(MainWindow window, string name) where T : Control =>
        Assert.IsType<T>(window.FindControl<T>(name));

    private static void Click(MainWindow window, Button button)
    {
        window.UpdateLayout();
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
        Assert.True(button.Bounds.Width > 0 && button.Bounds.Height > 0);
        var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
        Assert.True(center.HasValue);
        window.MouseMove(center.Value);
        window.MouseDown(center.Value, MouseButton.Left);
        window.MouseUp(center.Value, MouseButton.Left);
        window.MouseMove(new Point(0, 0));
        window.UpdateLayout();
    }

    private static void Save(MainWindow window, string path)
    {
        window.UpdateLayout();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        Assert.Equal(new PixelSize(1440, 860), frame.PixelSize);
        frame.Save(path, PngBitmapEncoderOptions.Default);
    }
}
