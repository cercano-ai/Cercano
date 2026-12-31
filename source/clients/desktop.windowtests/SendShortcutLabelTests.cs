using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// The Send button names the shortcut that actually submits, not a fixed platform chord.
public class SendShortcutLabelTests
{
    private static Button SendButton(MainWindow window) => Assert.Single(
        window.GetVisualDescendants().OfType<Button>(),
        b => b.Content is string text && text.StartsWith("Send", StringComparison.Ordinal));

    [AvaloniaFact]
    public void DefaultSendLabelShowsOnlyEnter()
    {
        var window = new MainWindow { DataContext = new WorkspaceViewModel() };
        window.Show();
        try
        {
            var editor = window.FindControl<ChatEditor>("Composer")!;
            Assert.Equal(new KeyGesture(Key.Enter), editor.SendGesture);
            var label = Assert.IsType<string>(SendButton(window).Content);
            Assert.Equal("Send  ↵", label);
            Assert.DoesNotContain("⌘", label);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void ConfiguredShortcutsKeepAccurateLabels()
    {
        var path = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid() + ".json");
        var window = new MainWindow { DataContext = new WorkspaceViewModel() };
        try
        {
            File.WriteAllText(path, """{"Theme":"cr4k3r_j4x","Size":16,"Shortcut":1}""");
            window.LoadAppearance(path, customThemes: new CustomThemes(path + ".themes"));
            window.Show();
            var editor = window.FindControl<ChatEditor>("Composer")!;
            Assert.Equal(new KeyGesture(Key.Enter, DesktopShortcuts.Primary), editor.SendGesture);
            var chord = OperatingSystem.IsMacOS() ? "Send  ⌘↵" : "Send  Ctrl ↵";
            Assert.Equal(chord, SendButton(window).Content);

            editor.SendGesture = null;
            Assert.Equal("Send", SendButton(window).Content);

            editor.SendGesture = new KeyGesture(Key.Enter);
            Assert.Equal("Send  ↵", SendButton(window).Content);
        }
        finally { window.Close(); File.Delete(path); }
    }
}
