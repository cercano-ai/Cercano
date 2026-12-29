using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class ChatTitleWindowTests
{
    private static RawInputModifiers Primary => OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

    [AvaloniaFact]
    public async Task PointerSelectsAndCopiesTitleWithoutEditingIt()
    {
        var model = new WorkspaceViewModel { Draft = "untouched draft" };
        var window = Show(model);
        try
        {
            var title = HeaderTitle(window);
            Assert.Equal("New chat", title.Text);
            var clipboard = Assert.IsAssignableFrom<IClipboard>(window.Clipboard);
            await clipboard.SetTextAsync("clipboard sentinel");
            Drag(window, title, 4, 8);
            Assert.True(title.IsFocused);
            Assert.Equal("chat", title.SelectedText);
            Copy(window);
            Assert.Equal("chat", await clipboard.TryGetTextAsync());

            window.KeyTextInput("edited");
            Key(window, PhysicalKey.Backspace);
            Assert.Equal("New chat", title.Text);
            Assert.Equal("New chat", model.Title);
            Assert.Equal("untouched draft", model.Draft);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task SwitchingChatsThroughSidebarRebindsTheCopyableTitle()
    {
        using var session = new TitleSession();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "fixture", default);
        model.Selected = model.Chats.Single(chat => chat.Id == "first");
        await model.HistoryLoaded;
        var window = Show(model);
        try
        {
            var header = HeaderTitle(window);
            Assert.Equal("Alpha notes", header.Text);
            Drag(window, header, 0, 5);
            Assert.Equal("Alpha", header.SelectedText);

            var rowTitle = window.GetVisualDescendants().OfType<TextBlock>().First(text =>
                text.Classes.Contains("chat-title") && text.Text == "Beta plans" && text.IsEffectivelyVisible);
            Click(window, rowTitle.GetVisualAncestors().OfType<Button>().First());
            await model.HistoryLoaded;
            window.UpdateLayout();
            Assert.Equal("second", model.Selected?.Id);
            Assert.Equal("Beta plans", header.Text);
            Assert.True(string.IsNullOrEmpty(header.SelectedText));

            var clipboard = Assert.IsAssignableFrom<IClipboard>(window.Clipboard);
            await clipboard.SetTextAsync("clipboard sentinel");
            Drag(window, header, 5, 10);
            Assert.Equal("plans", header.SelectedText);
            Copy(window);
            Assert.Equal("plans", await clipboard.TryGetTextAsync());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void LongTitleKeepsLabelStyleThemeAndNeighboringControls()
    {
        var longTitle = string.Concat(Enumerable.Repeat("Long chat title ", 30));
        var model = new WorkspaceViewModel { Selected = new("long", longTitle, "", "") };
        var window = Show(model, PaneLayout.MinimumWindowWidth);
        try
        {
            var header = HeaderTitle(window);
            var settingsTitle = window.FindControl<TextBlock>("SettingsTitle")!;
            Assert.Equal(longTitle, header.Text);
            Assert.Contains("label", header.Classes);
            var wordmark = window.GetVisualDescendants().OfType<TextBlock>().Single(text =>
                text.Classes.Contains("wordmark") && text.Text?.Trim() == "CERCANO");
            Assert.Equal(17, header.FontSize);
            Assert.Equal(wordmark.FontSize, header.FontSize);
            Assert.Equal(window.Resources["Orange"], wordmark.Foreground);
            Assert.Equal("Menlo", header.FontFamily.Name);
            Assert.Equal(Avalonia.Layout.VerticalAlignment.Center, header.VerticalAlignment);
            Assert.Equal(window.Resources["Cyan"], header.Foreground);
            Assert.Same(TextTrimming.CharacterEllipsis, header.TextTrimming);
            Assert.Equal(TextWrapping.NoWrap, header.TextWrapping);
            Assert.True(Assert.Single(header.TextLayout.TextLines).HasCollapsed);

            Assert.Equal(window.Resources["TextControlSelectionHighlightColor"], header.SelectionBrush);
            var oldBrush = header.SelectionBrush;
            Palette.Apply(window, "daylight");
            Assert.Equal(window.Resources["Cyan"], header.Foreground);
            Assert.Equal(window.Resources["TextControlSelectionHighlightColor"], header.SelectionBrush);
            Assert.NotEqual(oldBrush, header.SelectionBrush);

            window.UpdateLayout();
            Click(window, window.FindControl<Button>("HelpButton")!);
            Assert.True(window.FindControl<Panel>("HelpOverlay")!.IsVisible);
            Key(window, PhysicalKey.Escape);
            Key(window, PhysicalKey.Comma, Primary);
            Assert.True(settingsTitle.IsVisible);
            Assert.False(header.IsVisible);
            window.UpdateLayout();
            Click(window, window.FindControl<Button>("BackButton")!);
            Assert.True(header.IsVisible);
            Assert.False(settingsTitle.IsVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void TitleBarIs34DipWithContentsVerticallyCentered()
    {
        var window = Show(new WorkspaceViewModel());
        try
        {
            var surface = window.FindControl<Grid>("MainSurface")!;
            Assert.Equal(new GridLength(34), surface.RowDefinitions[0].Height);
            Assert.Equal(OperatingSystem.IsMacOS() ? 34 : -1, window.ExtendClientAreaTitleBarHeightHint);
            var header = window.FindControl<Grid>("AppHeader")!;
            Assert.Equal(34, header.Bounds.Height);
            Assert.Equal(34, window.FindControl<Border>("HeaderDragSurface")!.Bounds.Height);

            foreach (var name in new[] { "ProjectsToggle", "ChatTitle", "HelpButton", "PreviewToggle" })
            {
                var control = window.FindControl<Control>(name)!;
                var top = control.TranslatePoint(default, header)!.Value.Y;
                // Odd-height controls snap to whole DIPs, so allow half a DIP from the 17 DIP center line.
                var center = top + control.Bounds.Height / 2;
                Assert.True(Math.Abs(center - 17) <= 0.5, $"{name} center {center} is not on the 34 DIP bar's center line.");
            }
            var toggle = window.FindControl<ToggleButton>("ProjectsToggle")!;
            Assert.Equal(28, toggle.Bounds.Height);
            Assert.Equal(3, toggle.TranslatePoint(default, header)!.Value.Y, 1);
            Assert.Equal(32, toggle.Bounds.Width);
            Assert.Equal(17, HeaderTitle(window).FontSize);
        }
        finally { window.Close(); }
    }

    private static MainWindow Show(WorkspaceViewModel model, double width = 1440)
    {
        var window = new MainWindow { DataContext = model, Width = width };
        Palette.Apply(window, Palette.Names[0]);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        return window;
    }

    private static SelectableTextBlock HeaderTitle(Window window) =>
        Assert.IsType<SelectableTextBlock>(window.FindControl<Control>("ChatTitle"));

    private static void Copy(Window window)
    {
        // Avalonia Headless uses Ctrl+C even on a macOS host.
        Key(window, PhysicalKey.C, RawInputModifiers.Control);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Drag(Window window, TextBlock title, int start, int end)
    {
        Point At(int index)
        {
            var character = title.TextLayout.HitTestTextPosition(index);
            return title.TranslatePoint(new Point(character.X + 0.1, title.Bounds.Height / 2), window)!.Value;
        }
        var from = At(start);
        var to = At(end);
        window.MouseMove(from);
        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        window.MouseUp(to, MouseButton.Left);
    }

    private static void Click(Window window, Control control)
    {
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
    }

    private static void Key(Window window, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
    }

    private sealed class TitleSession : IAgentSession
    {
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("first", "Alpha notes", "", ""), new("second", "Beta plans", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
