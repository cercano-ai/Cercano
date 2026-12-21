using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class AppearanceTests
{
    [AvaloniaFact]
    public void SavedThemePicksUpAutomaticReplacement()
    {
        var dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        try
        {
            var store = new CustomThemes(dir.FullName);
            var path = Path.Combine(dir.FullName, "appearance.json");
            File.WriteAllText(path, """{"Theme":"Forest","Size":16,"Shortcut":0}""");
            foreach (var color in new[] { "#102030", "#EFEFEF" })
            {
                store.Import("Forest.yaml", System.Text.Encoding.UTF8.GetBytes($"colors: {{bg_deep: '{color}'}}"));
                var window = new MainWindow { DataContext = new WorkspaceViewModel() };
                try
                {
                    window.LoadAppearance(path, customThemes: store);
                    window.Show();
                    Assert.Equal(Color.Parse(color), Assert.IsAssignableFrom<ISolidColorBrush>(window.Background).Color);
                }
                finally { window.Close(); }
            }
        }
        finally { dir.Delete(true); }
    }

    [AvaloniaFact]
    public void PreviewAndReloadDevicePreferences()
    {
        var path = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid() + ".json");
        var window = new MainWindow { DataContext = new WorkspaceViewModel { Draft = "keep" } };
        try
        {
            File.WriteAllText(path, "invalid");
            window.LoadAppearance(path, customThemes: new CustomThemes(path + ".themes"));
            window.Show();
            void Click(Button b) => b.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Button Find(string name) => window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, name));
            Click(window.FindControl<Button>("SettingsButton")!);
            Click(Find("Appearance"));
            window.UpdateLayout();
            var choices = window.GetVisualDescendants().OfType<ComboBox>().Where(c => c.IsEffectivelyVisible).ToArray();
            var themes = choices.Single(c => c.ItemCount == 6);
            foreach (var (index, color) in new[] { (0,"#1A1A1A"), (1,"#0A0F0A"), (2,"#1A1033"), (4,"#EDF6E9"), (5,"#F7EEFA"), (3,"#FBF3E0") })
            {
                themes.SelectedIndex = index;
                Assert.Equal(Color.Parse(color), Assert.IsAssignableFrom<ISolidColorBrush>(window.Background).Color);
            }
            choices.Single(c => c.ItemCount == 3).SelectedIndex = 2;
            window.GetVisualDescendants().OfType<Slider>().Single(c => c.IsEffectivelyVisible).Value = 21;
            Assert.Equal("invalid", File.ReadAllText(path));
            Click(Find("Save preferences"));
            Assert.Equal("keep", Assert.IsAssignableFrom<TextBox>(window.FindControl<ChatEditor>("Composer")!.Child).Text);
            window.Close();
            window = new MainWindow { DataContext = new WorkspaceViewModel() };
            window.LoadAppearance(path, customThemes: new CustomThemes(path + ".themes"));
            window.Show();
            var editor = window.FindControl<ChatEditor>("Composer")!;
            Assert.Equal(21, Assert.IsAssignableFrom<TextBox>(editor.Child).FontSize);
            Assert.Null(editor.SendGesture);
            Assert.Equal(Color.Parse("#FBF3E0"), Assert.IsAssignableFrom<ISolidColorBrush>(window.Background).Color);
        }
        finally { window.Close(); File.Delete(path); }
    }
}
