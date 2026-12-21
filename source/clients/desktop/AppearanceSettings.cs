using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;

namespace Cercano.Desktop;

internal sealed record Appearance(string Theme = "cr4k3r_j4x", int Size = 16, int Shortcut = 0)
{
    public static Appearance Load(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length <= 4096 && JsonSerializer.Deserialize<Appearance>(file) is
                { Size: >= 12 and <= 24, Shortcut: >= 0 and <= 2 } value && !string.IsNullOrEmpty(value.Theme)) return value;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    public bool Save(string path)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write)) JsonSerializer.Serialize(file, this);
            File.Move(temp, path, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }
}

public partial class MainWindow
{
    private CustomThemes themes = CustomThemes.Default();
    private readonly Dictionary<string, Dictionary<string,string>> colors = new();
    private Appearance appearance = new();
    private string? appearancePath;

    public void LoadAppearance(string path, bool daylight = false, CustomThemes? customThemes = null)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException(nameof(path));
        appearancePath = path;
        if (customThemes != null) themes = customThemes;
        colors.Clear();
        try
        {
            foreach (var name in themes.Names())
                try { colors[name] = themes.Read(name); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var saved = Appearance.Load(path);
        if (!Palette.Names.Contains(saved.Theme) && !colors.ContainsKey(saved.Theme)) saved = saved with { Theme = Palette.Names[0] };
        ApplyAppearance(daylight ? saved with { Theme = "daylight" } : saved);
    }

    private void ApplyAppearance(Appearance value)
    {
        appearance = value;
        Palette.Apply(this, value.Theme, colors.GetValueOrDefault(value.Theme));
        Composer.SetTextSize(value.Size);
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        Composer.SendGesture = value.Shortcut == 2 ? null : new KeyGesture(Key.Enter,
            value.Shortcut == 1 ? modifier | KeyModifiers.Shift : modifier);
    }

    private sealed class AppearanceSettings : UserControl, ISettingsPage
    {
        public Task RefreshAsync(CancellationToken token) => Task.CompletedTask;

        public AppearanceSettings(MainWindow window)
        {
            var initial = window.appearance;
            string[] Names() => [.. Palette.Names, .. window.colors.Keys.Order(StringComparer.Ordinal)];
            var import = new Button { Content = "Import theme…" };
            var theme = new ComboBox { ItemsSource = Names(), SelectedItem = initial.Theme };
            var size = new Slider { Minimum = 12, Maximum = 24, Value = initial.Size, TickFrequency = 1,
                IsSnapToTickEnabled = true, Width = 180 };
            var modifier = OperatingSystem.IsMacOS() ? "Command" : "Control";
            var shortcut = new ComboBox { ItemsSource = new[] { modifier + "+Enter", modifier + "+Shift+Enter", "Button only" }, SelectedIndex = initial.Shortcut };
            var sample = new TextBlock { FontSize = initial.Size, Text = "Message Cercano…" };
            var label = new TextBlock { Text = $"Composer font size · {initial.Size}" };
            var save = new Button { Content = "Save preferences" };
            var status = new TextBlock();
            Content = new StackPanel { Spacing = 14, Children = {
                new TextBlock { Text = "Appearance", FontSize = 24 }, new TextBlock { Text = "Workspace theme" }, theme, import,
                new TextBlock { Text = "Imports replace custom themes with the same name in both clients." },
                label, size, sample, new TextBlock { Text = "Send shortcut · Enter adds a line" }, shortcut, save, status } };
            void Preview()
            {
                if (theme.SelectedItem is not string name || shortcut.SelectedIndex < 0) return;
                var value = new Appearance(name, (int)Math.Round(size.Value), shortcut.SelectedIndex);
                window.ApplyAppearance(value);
                sample.FontSize = value.Size;
                label.Text = $"Composer font size · {value.Size}";
                status.Text = "Preview · not saved";
            }
            import.Click += async (_, _) =>
            {
                import.IsEnabled = false;
                try
                {
                    var files = await window.StorageProvider.OpenFilePickerAsync(new()
                    {
                        Title = "Import theme", AllowMultiple = false,
                        FileTypeFilter = [new Avalonia.Platform.Storage.FilePickerFileType("Theme") { Patterns = ["*.yaml", "*.yml"] }]
                    });
                    if (files.Count == 0) return;
                    using var file = files[0];
                    await using var stream = await file.OpenReadAsync();
                    var data = new byte[CustomThemes.Limit + 1];
                    int count = await stream.ReadAtLeastAsync(data, data.Length, throwOnEndOfStream: false);
                    var name = window.themes.Import(file.Name, data[..count]);
                    window.colors[name] = window.themes.Read(name);
                    theme.ItemsSource = Names();
                    theme.SelectedItem = name;
                    Preview();
                    status.Text = "Imported. Save preferences to use this theme at startup.";
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
                { status.Text = "Could not import theme. Check the YAML colors and folder permissions."; }
                finally { import.IsEnabled = true; }
            };
            theme.SelectionChanged += (_, _) => Preview();
            shortcut.SelectionChanged += (_, _) => Preview();
            size.ValueChanged += (_, _) => Preview();
            save.Click += (_, _) => status.Text = window.appearancePath is string path && window.appearance.Save(path)
                ? "Saved on this device." : "Could not save. Changes apply to this window only.";
        }
    }
}
