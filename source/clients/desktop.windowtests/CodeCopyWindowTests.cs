using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class CodeCopyWindowTests
{
    private const string First = "  alpha  \n\n\tbravo";
    private const string Second = "    charlie\n  delta";
    private const string Opening = "Inline `example` stays inline.\n\n```text\n" + First;
    private const string Between = "\n```\n\n~~~\n";
    private const string Saved = Opening + Between + Second + "\n~~~";

    [AvaloniaFact]
    public async Task SavedHistoryCopiesOnlyEachBlocksCodeAndKeepsHeadersClear()
    {
        using var app = new CancellationTokenSource();
        using var session = new SavedSession();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "fixture", app.Token);
        vm.Selected = Assert.Single(vm.Chats);
        await vm.HistoryLoaded;
        var window = Show(vm.Transcript);
        try
        {
            var buttons = CopyButtons(window);
            Assert.Equal(2, buttons.Length); // no button for the inline span
            CheckPlacement(window, buttons[0], "text", First);
            CheckPlacement(window, buttons[1], null, Second);

            var initialIcon = Shape(buttons[0]);
            var otherIcon = Shape(buttons[1]);
            var originalColor = IconColor(buttons[0]);
            Assert.Equal(ResourceColor(window, "InlineCode"), originalColor);
            Palette.Apply(window, "daylight");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.NotEqual(originalColor, IconColor(buttons[0]));
            Assert.Equal(ResourceColor(window, "InlineCode"), IconColor(buttons[0]));
            Assert.DoesNotContain(buttons[0].GetVisualDescendants().OfType<Border>(),
                border => border.Background is ISolidColorBrush { Color.A: > 0 });
            Click(window, buttons[0]);
            Assert.Equal(First, await window.Clipboard!.TryGetTextAsync());
            Assert.NotSame(initialIcon, Shape(buttons[0]));
            Assert.Equal(ResourceColor(window, "Success"), IconColor(buttons[0]));
            Assert.Same(otherIcon, Shape(buttons[1]));
            Click(window, buttons[1]);
            Assert.Equal(Second, await window.Clipboard!.TryGetTextAsync());
            Assert.NotSame(otherIcon, Shape(buttons[1]));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while (!ReferenceEquals(initialIcon, Shape(buttons[0])) || !ReferenceEquals(otherIcon, Shape(buttons[1])))
                await Task.Delay(20, timeout.Token);
        }
        finally { window.Close(); app.Cancel(); }
    }

    [AvaloniaFact]
    public async Task StreamingFencesCopyCurrentTextBeforeAndAfterDeltasAndCompletion()
    {
        var rows = new TranscriptRows();
        rows.Append(new TranscriptRow("live", TranscriptKind.Assistant, Opening, streaming: true));
        var window = Show(rows);
        try
        {
            await ClickAndCheck(Assert.Single(CopyButtons(window)), First);
            rows.AppendDelta("live", Between + "    charlie");
            window.UpdateLayout();
            Assert.Equal(2, CopyButtons(window).Length);
            await ClickAndCheck(CopyButtons(window)[1], "    charlie");
            rows.AppendDelta("live", "\n  delta\n~~~", complete: true);
            window.UpdateLayout();
            var button = CopyButtons(window)[1];
            CheckPlacement(window, button, null, Second);
            // Tab from the preceding selectable prose, then activate with Enter.
            await window.Clipboard!.SetTextAsync("synthetic sentinel");
            var prose = window.GetVisualDescendants().OfType<SelectableTextBlock>().First();
            Assert.True(prose.Focus());
            Key(window, PhysicalKey.Tab);
            Assert.True(CopyButtons(window)[0].IsFocused);
            Key(window, PhysicalKey.Enter);
            Assert.Equal(First, await window.Clipboard!.TryGetTextAsync());
            await ClickAndCheck(button, Second);
        }
        finally { window.Close(); }

        async Task ClickAndCheck(Button button, string expected)
        {
            Click(window, button);
            Assert.Equal(expected, await window.Clipboard!.TryGetTextAsync());
        }
    }

    [AvaloniaFact]
    public async Task CopyClickLeavesTranscriptDragSelectionIntact()
    {
        var rows = new TranscriptRows();
        rows.Append(new TranscriptRow("a", TranscriptKind.Assistant, Saved));
        var window = Show(rows);
        try
        {
            var prose = window.GetVisualDescendants().OfType<SelectableTextBlock>().First();
            var code = window.GetVisualDescendants().OfType<SelectableTextBlock>().Single(t => t.Text == First);
            var from = prose.TranslatePoint(new Point(0.25, prose.Bounds.Height / 2), window)!.Value;
            var to = code.TranslatePoint(new Point(code.Bounds.Width - 1, code.Bounds.Height - 3), window)!.Value;
            window.MouseMove(from);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            window.MouseUp(to, MouseButton.Left);
            Assert.NotEmpty(prose.SelectedText);
            Assert.Equal(First, code.SelectedText);
            var selectedProse = prose.SelectedText;

            var button = CopyButtons(window)[0];
            var point = Bounds(window, button).Center;
            window.MouseMove(point);
            Assert.Equal(selectedProse, prose.SelectedText);
            window.MouseDown(point, MouseButton.Left);
            Assert.True(prose.IsFocused);
            Assert.Equal(selectedProse, prose.SelectedText);
            window.MouseUp(point, MouseButton.Left);
            Assert.Equal(First, await window.Clipboard!.TryGetTextAsync());
            Assert.Equal(selectedProse, prose.SelectedText);
            Assert.Equal(First, code.SelectedText);

            prose.Copy();
            Assert.Equal(selectedProse + "\n" + First, await window.Clipboard!.TryGetTextAsync());
        }
        finally { window.Close(); }
    }

    private static Window Show(TranscriptRows rows)
    {
        var window = new Window
        {
            Width = 360, Height = 480,
            Content = new ScrollViewer { Content = new TranscriptControl(rows) }
        };
        Palette.Apply(window, "cr4k3r_j4x");
        window.Show();
        window.UpdateLayout();
        return window;
    }

    private static Button[] CopyButtons(Window window) => window.GetVisualDescendants().OfType<Button>()
        .Where(b => AutomationProperties.GetName(b) == "Copy code").ToArray();

    private static Geometry? Shape(Button button) =>
        Assert.IsType<Avalonia.Controls.Shapes.Path>(button.Content).Data;

    private static Color IconColor(Button button) => Assert.IsAssignableFrom<ISolidColorBrush>(
        Assert.IsType<Avalonia.Controls.Shapes.Path>(button.Content).Stroke).Color;

    private static Color ResourceColor(Window window, string key) =>
        Assert.IsAssignableFrom<ISolidColorBrush>(window.Resources[key]).Color;

    private static void CheckPlacement(Window window, Button button, string? language, string expected)
    {
        Assert.Equal("Copy code", ToolTip.GetTip(button));
        Assert.True(button.Focusable);
        var text = Assert.Single(window.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text == expected);
        var code = Bounds(window, text);
        var copy = Bounds(window, button);
        Assert.InRange(copy.Width, 16, 28);
        Assert.Equal(code.Right, copy.Right, 1);
        Assert.True(copy.Bottom <= code.Top);
        if (language != null)
        {
            var label = Bounds(window, Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == language));
            Assert.Equal(code.Left, label.Left, 1);
            Assert.True(label.Right <= copy.Left);
            Assert.InRange(label.Center.Y, copy.Top, copy.Bottom);
        }
    }

    private static Rect Bounds(Window window, Control control) =>
        new(control.TranslatePoint(default, window)!.Value, control.Bounds.Size);

    private static void Click(Window window, Button button)
    {
        var point = Bounds(window, button).Center;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Key(Window window, PhysicalKey key)
    {
        window.KeyPressQwerty(key, RawInputModifiers.None);
        window.KeyReleaseQwerty(key, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class SavedSession : IAgentSession
    {
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("saved", "Saved chat", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new HistoryPage(false, [new() { Id = "a1", Role = "assistant", Content = Saved }]);
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
