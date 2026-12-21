using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class AppearanceTests
{
    private static Button AppearancePage(MainWindow window) => window.FindControl<StackPanel>("SettingsMenu")!
        .Children.OfType<Button>().Single(button => Equals(button.Content, "Appearance"));

    [AvaloniaFact]
    public void CloneAndEditWithoutChangingTheBuiltin()
    {
        var dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        var store = new CustomThemes(dir.FullName);
        var window = new MainWindow { DataContext = new WorkspaceViewModel() };
        try
        {
            window.LoadAppearance(Path.Combine(dir.FullName, "prefs.json"), customThemes: store);
            window.Show();
            void Click(Button b) => b.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Button Find(string name) => window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, name));
            Click(window.FindControl<Button>("SettingsButton")!);
            Click(AppearancePage(window));
            window.UpdateLayout();
            Assert.False(Find("Save theme").IsEnabled);
            var boxes = window.GetVisualDescendants().OfType<TextBox>();
            boxes.Single(b => b.Name == "ThemeName").Text = "Night";
            Click(Find("Save as"));
            Assert.Equal(ThemeRoles.Builtin("cr4k3r_j4x"), store.Read("Night"));
            Assert.True(Find("Save theme").IsEnabled);
            boxes.Single(b => b.Name == "ThemeColor").Text = "#123456";
            Click(Find("Apply color"));
            Assert.NotEqual("#123456", store.Read("Night")["primary"]);
            Click(Find("Save theme"));
            Assert.Equal("#123456", store.Read("Night")["primary"]);
        }
        finally { window.Close(); dir.Delete(true); }
    }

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
    public void DeleteThemeImmediatelyResetsSavedAppearanceAndDisablesDeleteForBuiltIns()
    {
        var dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        try
        {
            var themesDir = Path.Combine(dir.FullName, "themes");
            var store = new CustomThemes(themesDir);
            var themePath = Path.Combine(themesDir, "Forest.yaml");
            store.Import("Forest.yaml", "colors: {bg_deep: '#102030'}"u8.ToArray());
            var path = Path.Combine(dir.FullName, "appearance.json");
            File.WriteAllText(path, """{"Theme":"Forest","Size":16,"Shortcut":0}""");
            var window = new MainWindow { DataContext = new WorkspaceViewModel() };
            try
            {
                window.LoadAppearance(path, customThemes: store);
                window.Show();
                void Click(Button b) => b.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Button Find(string name) => window.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.IsEffectivelyVisible && Equals(b.Content, name));
                Click(window.FindControl<Button>("SettingsButton")!);
                Click(AppearancePage(window));
                window.UpdateLayout();
                var themes = window.GetVisualDescendants().OfType<ComboBox>()
                    .Single(c => c.IsEffectivelyVisible && Equals(c.SelectedItem, "Forest"));
                var delete = Find("Delete theme");
                Assert.True(delete.IsEffectivelyEnabled);
                Assert.True(File.Exists(themePath));
                Assert.Equal(Color.Parse("#102030"), Assert.IsAssignableFrom<ISolidColorBrush>(window.Background).Color);

                Click(delete);

                Assert.False(File.Exists(themePath));
                Assert.DoesNotContain("Forest", themes.Items.OfType<string>());
                Assert.Equal("cr4k3r_j4x", themes.SelectedItem);
                Assert.Equal(Color.Parse("#1A1A1A"), Assert.IsAssignableFrom<ISolidColorBrush>(window.Background).Color);
                using var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
                Assert.Equal("cr4k3r_j4x", saved.RootElement.GetProperty("Theme").GetString());
                Assert.False(delete.IsEffectivelyEnabled);
                foreach (var builtIn in new[] { "phosphor", "synthwave", "daylight", "meadow", "dawnwave" })
                {
                    themes.SelectedItem = builtIn;
                    Assert.Equal(builtIn, themes.SelectedItem);
                    Assert.False(delete.IsEffectivelyEnabled);
                }
            }
            finally { window.Close(); }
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
            Click(AppearancePage(window));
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
            using var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal("daylight", saved.RootElement.GetProperty("Theme").GetString());
            Assert.Equal(16, saved.RootElement.GetProperty("Size").GetInt32());
            Assert.Equal(0, saved.RootElement.GetProperty("Shortcut").GetInt32());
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
