using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class DesktopHelpTests
{
    private static RawInputModifiers Primary => OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
    private static string PrimaryLabel => OperatingSystem.IsMacOS() ? "Cmd" : "Ctrl";

    [AvaloniaFact]
    public void F1ShowsDesktopReferenceAndEscapeRestoresComposerSelection()
    {
        var model = new WorkspaceViewModel { Draft = "synthetic draft" };
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            var composer = Control<ChatEditor>(window, "Composer");
            var editor = Assert.IsAssignableFrom<TextBox>(composer.Child);
            Assert.True(editor.Focus());
            editor.SelectionStart = 1;
            editor.SelectionEnd = 5;
            Key(window, PhysicalKey.F1);
            var help = Control<Panel>(window, "HelpOverlay");
            var close = Control<Button>(window, "HelpClose");
            Assert.True(help.IsVisible);
            Assert.True(close.IsFocused);
            Assert.False(editor.IsEffectivelyEnabled);
            Assert.Contains("press Enter in the composer", Text(window, "HelpSend"));
            Assert.Contains($"{PrimaryLabel}+F", Text(window, "HelpFind"));
            Assert.Contains($"{PrimaryLabel}+,", Text(window, "HelpSettings"));
            Assert.Equal($"Desktop assembly version: {typeof(MainWindow).Assembly.GetName().Version}", Text(window, "HelpVersion"));
            var reference = help.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
            Assert.Contains(reference, t => t?.Contains("without stopping the task") == true);
            Assert.Contains(reference, t => t?.Contains("does not close the tab") == true);

            Key(window, PhysicalKey.F1); // An additional F1 must not replace the saved focus.
            Key(window, PhysicalKey.F, Primary);
            Key(window, PhysicalKey.Comma, Primary);
            Assert.False(Control<Border>(window, "FindBar").IsVisible);
            Assert.False(Control<Grid>(window, "SettingsRoot").IsVisible);
            Key(window, PhysicalKey.Escape);
            Assert.False(help.IsVisible);
            Assert.True(editor.IsFocused);
            Assert.Same(editor, composer.Child);
            Assert.Equal((1, 5), (editor.SelectionStart, editor.SelectionEnd));
            Assert.Equal("synthetic draft", model.Draft);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void AccessibleHelpButtonUsesSavedSendPreferencesAndDaylight()
    {
        var path = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid() + ".json");
        var window = new MainWindow { DataContext = new WorkspaceViewModel() };
        try
        {
            File.WriteAllText(path, """{"Theme":"daylight","Size":16,"Shortcut":1}""");
            window.LoadAppearance(path);
            window.Show();
            var help = Control<Button>(window, "HelpButton");
            Assert.Equal("Help", AutomationProperties.GetName(help));
            Assert.True(help.Focus());
            Key(window, PhysicalKey.Space);
            Assert.True(Control<Panel>(window, "HelpOverlay").IsVisible);
            Assert.Contains($"{PrimaryLabel}+Enter", Text(window, "HelpSend"));
            Assert.Equal(ThemeVariant.Light, window.ActualThemeVariant);
            Assert.Equal(window.Resources["Surface"], Control<Border>(window, "HelpCard").Background);
            Key(window, PhysicalKey.Space); // Activates Close help.
            Assert.True(help.IsFocused);
            Assert.False(Control<Panel>(window, "HelpOverlay").IsVisible);

            File.WriteAllText(path, """{"Theme":"daylight","Size":16,"Shortcut":2}""");
            window.LoadAppearance(path);
            window.UpdateLayout();
            var point = help.TranslatePoint(new Point(help.Bounds.Width / 2, help.Bounds.Height / 2), window);
            Assert.True(point.HasValue);
            window.MouseMove(point.Value);
            window.MouseDown(point.Value, MouseButton.Left);
            window.MouseUp(point.Value, MouseButton.Left);
            Assert.True(Control<Panel>(window, "HelpOverlay").IsVisible);
            Assert.Contains("keyboard send shortcut is disabled", Text(window, "HelpSend"));
            // No key is advertised for sending; only the Shift+Enter newline hint remains.
            Assert.DoesNotContain("press", Text(window, "HelpSend"));
        }
        finally { window.Close(); File.Delete(path); }
    }

    [AvaloniaFact]
    public void EscapeClosesHelpBeforeFindOrSettings()
    {
        var window = new MainWindow { DataContext = new WorkspaceViewModel() };
        window.Show();
        try
        {
            var editor = Assert.IsAssignableFrom<TextBox>(Control<ChatEditor>(window, "Composer").Child);
            editor.Focus();
            Key(window, PhysicalKey.F, Primary);
            var query = Control<TextBox>(window, "FindQuery");
            query.Text = "synthetic search";
            Key(window, PhysicalKey.F1);
            Key(window, PhysicalKey.Escape);
            Assert.True(query.IsFocused);
            Assert.Equal("synthetic search", query.Text);
            Key(window, PhysicalKey.Escape);
            Assert.True(editor.IsFocused);

            Key(window, PhysicalKey.Comma, Primary);
            var settings = Control<Grid>(window, "SettingsRoot");
            Assert.True(settings.IsVisible);
            var back = Control<Button>(window, "BackButton");
            Assert.True(back.IsFocused);
            Key(window, PhysicalKey.F1);
            Key(window, PhysicalKey.Escape);
            Assert.True(settings.IsVisible);
            Assert.True(back.IsFocused);
            Key(window, PhysicalKey.Escape);
            Assert.False(settings.IsVisible);
            Assert.True(editor.IsFocused);
        }
        finally { window.Close(); }
    }

    private static T Control<T>(MainWindow window, string name) where T : Control => window.FindControl<T>(name)!;
    private static string Text(MainWindow window, string name) => Control<TextBlock>(window, name).Text!;

    private static void Key(MainWindow window, PhysicalKey key, RawInputModifiers mods = RawInputModifiers.None)
    {
        window.KeyPressQwerty(key, mods);
        window.KeyReleaseQwerty(key, mods);
    }
}
