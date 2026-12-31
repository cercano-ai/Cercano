using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml.MarkupExtensions;
using static Cercano.Desktop.SettingsUi;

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
        // Shortcut 0 sends on Enter (Shift+Enter adds a line); 1 keeps the
        // platform-modifier chord as the alternative; 2 disables the gesture.
        Composer.SendGesture = value.Shortcut == 2 ? null : new KeyGesture(Key.Enter,
            value.Shortcut == 1 ? DesktopShortcuts.Primary : KeyModifiers.None);
    }

    private sealed class AppearanceSettings : UserControl, ISettingsPage
    {
        public Task RefreshAsync(CancellationToken token) => Task.CompletedTask;

        public AppearanceSettings(MainWindow window)
        {
            var initial = window.appearance;
            string[] Names() => [.. Palette.Names, .. window.colors.Keys.Order(StringComparer.Ordinal)];
            var import = new Button { Content = "Import theme…" };
            var delete = new Button { Content = "Delete theme", IsEnabled = window.colors.ContainsKey(initial.Theme) };
            var theme = new ComboBox { ItemsSource = Names(), SelectedItem = initial.Theme };
            var size = new Slider { Classes = { "settings-slider" }, Minimum = 12, Maximum = 24, Value = initial.Size, TickFrequency = 1,
                IsSnapToTickEnabled = true, Width = 180 };
            var modifier = OperatingSystem.IsMacOS() ? "Command" : "Control";
            var shortcut = new ComboBox { ItemsSource = new[] { "Enter", modifier + "+Enter", "Button only" }, SelectedIndex = initial.Shortcut };
            var sample = Text("Message Cercano…", initial.Size, "Body");
            sample.Name = "ComposerSample";
            var label = Label($"{initial.Size} px", "Gold");
            var save = new Button { Content = "Save preferences" };
            var status = Text("");
            var working = new Dictionary<string,string>();
            var role = new ComboBox { Name = "ThemeRole" };
            var hex = new TextBox { Name = "ThemeColor", PlaceholderText = "#RRGGBB", MaxLength = 7 };
            var clone = new TextBox { Name = "ThemeName", PlaceholderText = "New theme name", MaxLength = 128 };
            var saveTheme = new Button { Content = "Save theme" };
            var saveAs = new Button { Content = "Save as" };
            var apply = new Button { Content = "Apply color" };
            role.SelectionChanged += (_, _) => hex.Text = role.SelectedItem is string key ? working[key] : "";
            void LoadRoles(string name)
            {
                working = ThemeRoles.Builtin(window.colors.ContainsKey(name) ? Palette.Names[0] : name);
                if (window.colors.TryGetValue(name, out var custom))
                    foreach (var pair in custom) working[pair.Key] = pair.Value;
                saveTheme.IsEnabled = custom != null;
                role.SelectedIndex = -1;
                role.ItemsSource = working.Keys.Order(StringComparer.Ordinal).ToArray();
                role.SelectedItem = "primary";
                clone.Text = "";
            }
            LoadRoles(initial.Theme);
            AutomationProperties.SetName(size, "Font size");
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            hex.Width = 110;
            clone.Width = 200;
            var chips = Inline(7);
            foreach (var ink in new[] { "Orange", "Gold", "Lime", "Cyan", "Warning", "Error" })
                chips.Children.Add(Fill(new Border { Width = 30, Height = 18, CornerRadius = new(3) }, ink));
            var composer = Fill(new Border { Child = sample, Padding = new(14), BorderThickness = new(0, 2, 0, 0) }, "Surface");
            composer.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Lime"));
            Content = Page("Appearance", "Preview the workspace theme and adjust the text editor.",
                Group("Theme",
                    Row("Color scheme", "Applies immediately across the desktop.", Choice(theme)),
                    Row("Palette", "", chips),
                    Row("Custom themes", "Imports replace custom themes with the same name in both clients.",
                        Inline(8, ActionButton(import), ActionButton(delete, ActionKind.Danger)))),
                Group("Composer",
                    Row("Font size", "", Inline(16, size, label)),
                    Row("Send shortcut", "Shift+Enter adds a line.", Choice(shortcut))),
                // Generic labels show each role without imitating a real conversation.
                Stack(12, Heading("Live preview"),
                    Fill(new Border { Child = Label("▶  Your message", "Lime", 14), Padding = new(14) }, "Navy"),
                    Label("✓  Tool activity", "Success"), Text("Assistant reply", 16, "Body"),
                    Inline(12, Label("recap", "Lime"), Label("Conversation summary", "Gold")), composer),
                Columns("Auto,16,*", ActionButton(save, ActionKind.Primary), new Border(), status),
                Group("Theme colors",
                    Row("Color role", "", Choice(role)),
                    Row("Color value", "Preview a color before saving the theme.", Inline(8, hex, ActionButton(apply))),
                    Row("Current custom theme", "Built-in themes cannot be changed.", ActionButton(saveTheme)),
                    Row("New theme", "", Inline(8, clone, ActionButton(saveAs)))));
            AutomationProperties.SetName(hex, "Color value");
            AutomationProperties.SetName(clone, "New theme name");
            void Preview()
            {
                if (theme.SelectedItem is not string name || shortcut.SelectedIndex < 0) return;
                var value = new Appearance(name, (int)Math.Round(size.Value), shortcut.SelectedIndex);
                window.ApplyAppearance(value);
                sample.FontSize = value.Size;
                label.Text = $"{value.Size} px";
                status.Text = "Preview · not saved";
            }
            void SelectTheme(string name, string message)
            {
                LoadRoles(name);
                delete.IsEnabled = window.colors.ContainsKey(name);
                Preview();
                status.Text = window.appearancePath is string path && (Appearance.Load(path) with { Theme = name }).Save(path)
                    ? message : message + " Could not save the startup selection.";
            }
            void RefreshNames(string name, string message)
            {
                theme.SelectionChanged -= SelectionChanged;
                theme.ItemsSource = Names();
                theme.SelectedItem = name;
                theme.SelectionChanged += SelectionChanged;
                SelectTheme(name, message);
            }
            void SelectionChanged(object? sender, SelectionChangedEventArgs args)
            {
                if (theme.SelectedItem is string name) SelectTheme(name, $"Theme: {name}");
            }
            bool ApplyColor()
            {
                if (role.SelectedItem is not string key || !CustomThemes.IsColor(hex.Text ?? ""))
                {
                    status.Text = "Enter a color such as #0088FF.";
                    return false;
                }
                working[key] = hex.Text!;
                Palette.Apply(window, window.appearance.Theme, working);
                status.Text = "Color preview · save the theme to keep changes.";
                return true;
            }
            apply.Click += (_, _) => ApplyColor();
            void SaveTheme(string name)
            {
                if (!ApplyColor()) return;
                try
                {
                    window.themes.Save(name, working);
                    window.colors[name] = new(working);
                    RefreshNames(name, $"Saved {name}.");
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
                { status.Text = "Could not save. Check the name and theme folder permissions."; }
            }
            saveAs.Click += (_, _) => SaveTheme(clone.Text?.Trim() ?? "");
            saveTheme.Click += (_, _) =>
            {
                if (theme.SelectedItem is string name && window.colors.ContainsKey(name)) SaveTheme(name);
            };
            delete.Click += (_, _) =>
            {
                if (theme.SelectedItem is not string name || !window.colors.ContainsKey(name)) return;
                try { window.themes.Delete(name); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    status.Text = "Could not delete the shared theme.";
                    return;
                }
                window.colors.Remove(name);
                RefreshNames(Palette.Names[0], $"Deleted {name}.");
            };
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
                    RefreshNames(name, $"Imported {name}.");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
                { status.Text = "Could not import theme. Check the YAML colors and folder permissions."; }
                finally { import.IsEnabled = true; }
            };
            theme.SelectionChanged += SelectionChanged;
            shortcut.SelectionChanged += (_, _) => Preview();
            size.ValueChanged += (_, _) => Preview();
            save.Click += (_, _) => status.Text = window.appearancePath is string path && window.appearance.Save(path)
                ? "Saved on this device." : "Could not save. Changes apply to this window only.";
        }
    }
}
