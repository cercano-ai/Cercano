using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// The shared action button styles, checked on rendered pixels at rest, on hover and after leaving.
public sealed class ActionButtonStyleTests
{
    [AvaloniaTheory]
    [InlineData("cr4k3r_j4x")]
    [InlineData("daylight")]
    public async Task ComposerActionsUseSharedStyles(string theme)
    {
        using var session = new HeldReplySession();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "test", default);
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            Palette.Apply(window, theme);
            model.Draft = "first";
            window.UpdateLayout();
            var send = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                b => b.IsEffectivelyVisible && b.Content is string text && text.StartsWith("Send", StringComparison.Ordinal));
            var failures = new List<string>();
            ActionButtonProbe.Collect(window, send, "action-primary", failures);
            ActionButtonProbe.Collect(window, ActionButtonProbe.Find(window, "+ Image"), "action-secondary", failures);

            var reply = model.Send();
            try
            {
                model.Draft = "follow up";
                window.UpdateLayout();
                ActionButtonProbe.Collect(window, ActionButtonProbe.Find(window, "Stop"), "action-danger", failures);
                ActionButtonProbe.Collect(window, ActionButtonProbe.Find(window, "Queue"), "action-primary", failures);
            }
            finally
            {
                session.Reply.TrySetResult();
                await reply;
            }
            Assert.True(failures.Count == 0, $"[{theme}]\n" + string.Join("\n", failures));
        }
        finally { window.Close(); }
    }

    // Dialogs have no MainWindow styles or palette, so these colors must come from the application.
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void StandaloneDialogsUseSharedStyles(bool daylight)
    {
        CheckWindow(new TakeoverDialog("chat-id"), daylight, ("Cancel", "action-secondary"), ("Take over here", "action-primary"));
        CheckWindow(new RecoveryDialog(new RecoveryWarning("chat-id", "old", "1", "op", "new")), daylight,
            ("Cancel", "action-secondary"), ("Terminate old host and recover", "action-danger"));
    }

    [AvaloniaTheory]
    [InlineData("cr4k3r_j4x")]
    [InlineData("daylight")]
    public void SettingsActionsUseSharedStyles(string theme)
    {
        var window = OpenSettings("Appearance");
        try
        {
            Palette.Apply(window, theme);
            window.UpdateLayout();
            foreach (var (text, kind) in new[] { ("Import theme…", "action-secondary"), ("Delete theme", "action-danger"),
                ("Save preferences", "action-primary") })
            {
                var button = ActionButtonProbe.Find(window, text);
                button.IsEnabled = true; // Built-in themes disable Delete; only its appearance is checked here.
                button.BringIntoView();
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                ActionButtonProbe.Check(window, button, kind);
            }
        }
        finally { window.Close(); }
    }

    // A new settings button without a shared style, or with a local color, fails here.
    [AvaloniaTheory]
    [InlineData("General")]
    [InlineData("Cloud accounts")]
    [InlineData("Routing")]
    [InlineData("Runtime")]
    [InlineData("Local models")]
    [InlineData("MCP")]
    [InlineData("Appearance")]
    [InlineData("Context")]
    public void EverySettingsButtonHasOneSharedStyle(string name)
    {
        var window = OpenSettings(name);
        try
        {
            var buttons = window.FindControl<Grid>("PageHost")!.GetVisualDescendants().OfType<Button>()
                .Where(b => b.GetType() == typeof(Button) && b.TemplatedParent == null).ToArray();
            Assert.All(buttons, button =>
            {
                Assert.Single(button.Classes, c => c.StartsWith("action-", StringComparison.Ordinal));
                foreach (var property in new AvaloniaProperty[] { Button.ForegroundProperty, Button.BackgroundProperty, Button.BorderBrushProperty })
                    Assert.NotEqual(Avalonia.Data.BindingPriority.LocalValue, Avalonia.Diagnostics.AvaloniaObjectExtensions.GetDiagnostic(button, property).Priority);
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(nameof(ActionKind.Primary))]
    [InlineData(nameof(ActionKind.Secondary))]
    [InlineData(nameof(ActionKind.Danger))]
    public void PressedFocusAndDisabledStatesAreShared(string name)
    {
        var kind = Enum.Parse<ActionKind>(name);
        var button = new Button { Content = "Action", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }.As(kind);
        var clicks = 0;
        button.Click += (_, _) => clicks++;
        var window = new Window { Width = 200, Height = 120, Content = button };
        window.Show();
        try
        {
            window.UpdateLayout();
            Border Part(string part) => button.GetVisualDescendants().OfType<Border>().Single(b => b.Name == part);
            Assert.True(button.Focus(NavigationMethod.Tab));
            window.UpdateLayout();
            Assert.True(window.TryFindResource("Gold", window.ActualThemeVariant, out var gold));
            Assert.Equal(((ISolidColorBrush)gold!).Color, ((ISolidColorBrush)Part("PART_Focus").BorderBrush!).Color);

            var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseMove(center);
            Assert.Equal("Hand", Assert.IsAssignableFrom<InputElement>(window.InputHitTest(center)).Cursor?.ToString());
            window.MouseDown(center, MouseButton.Left);
            window.UpdateLayout();
            Assert.Equal(kind == ActionKind.Secondary ? 0.7 : 0.85, Part("PART_Tint").Opacity, 3);
            window.MouseUp(center, MouseButton.Left);
            Assert.Equal(1, clicks);

            button.IsEnabled = false;
            window.UpdateLayout();
            Assert.Equal(0.7, button.Opacity, 3);
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Assert.Equal(1, clicks);
        }
        finally { window.Close(); }
    }

    private static void CheckWindow(Window window, bool daylight, params (string Text, string Kind)[] buttons)
    {
        window.RequestedThemeVariant = daylight ? ThemeVariant.Light : ThemeVariant.Dark;
        window.Show();
        try
        {
            window.UpdateLayout();
            foreach (var (text, kind) in buttons)
                ActionButtonProbe.Check(window, ActionButtonProbe.Find(window, text), kind);
        }
        finally { window.Close(); }
    }

    private static MainWindow OpenSettings(string page)
    {
        var window = new MainWindow { Width = 1440, Height = 860, DataContext = new WorkspaceViewModel() };
        window.Show();
        void Click(Button button)
        {
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
        }
        Click(window.FindControl<Button>("SettingsButton")!);
        Click(window.FindControl<StackPanel>("SettingsMenu")!.Children.OfType<Button>().Single(b => Equals(b.Content, page)));
        return window;
    }

    private sealed class HeldReplySession : IAgentSession, ITurnSession
    {
        public TaskCompletionSource Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? PinnedConversation => "mine";

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("mine", "Own", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Reply.Task.WaitAsync(token);
            yield break;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }
}

/// <summary>Compares a button's rendered fill, border and ink with its shared action style.</summary>
internal static class ActionButtonProbe
{
    private static readonly Point Away = new(1, 1);

    internal static Button Find(Window window, string text) => Assert.Single(
        window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, text) && b.IsEffectivelyVisible);

    internal static void Check(Window window, Button button, string kind)
    {
        var failures = new List<string>();
        Collect(window, button, kind, failures);
        Assert.True(failures.Count == 0, $"[{window.ActualThemeVariant}]\n" + string.Join("\n", failures));
    }

    internal static void Collect(Window window, Button button, string kind, List<string> failures)
    {
        Color Role(string key) => window.TryFindResource(key, window.ActualThemeVariant, out var value) &&
            value is ISolidColorBrush brush ? brush.Color : throw new Xunit.Sdk.XunitException($"missing brush {key}");
        var (color, solid, solidInk) = kind switch
        {
            "action-primary" => (Role("Orange"), Role("ApproveHover"), Role("ApproveHoverInk")),
            "action-danger" => (Role("Danger"), Role("Danger"), Colors.White),
            _ => (Role("Line"), default, Role("Strong")),
        };
        var neutral = kind == "action-secondary";
        var restInk = neutral ? Role("Body") : kind == "action-danger" ? Role("DangerInk") : color;
        var tint = kind == "action-danger" ? 0.16 : 0.14;
        void Expect(string state, string part, Color expected, Color actual)
        {
            if (Math.Abs(expected.R - actual.R) > 2 || Math.Abs(expected.G - actual.G) > 2 ||
                Math.Abs(expected.B - actual.B) > 2 || expected.A != actual.A)
                failures.Add($"{button.Content} {state} {part}: expected {expected}, rendered {actual}");
        }

        Move(window, Away);
        var size = button.Bounds.Size;
        var origin = button.TranslatePoint(default, window)!.Value;
        var inside = origin + new Point(size.Width - 5, size.Height / 2);
        var page = Pixel(window, origin + new Point(size.Width / 2, -5));
        void AtRest(string state)
        {
            Expect(state, "fill", neutral ? page : Blend(page, color, tint), Pixel(window, inside));
            Expect(state, "ink", restInk, Solid(button.Foreground));
            Expect(state, "border", neutral ? Role("Muted") : color, Solid(button.BorderBrush));
        }

        AtRest("rest");
        Move(window, inside);
        Assert.True(button.IsPointerOver, $"{button.Content} is not hoverable");
        Expect("hover", "fill", neutral ? Blend(page, color, 0.45) : solid, Pixel(window, inside));
        Expect("hover", "ink", solidInk, Solid(button.Foreground));
        Expect("hover", "border", neutral ? Role("Strong") : solid, Solid(button.BorderBrush));
        Assert.Equal(size, button.Bounds.Size);
        Move(window, Away);
        Assert.False(button.IsPointerOver);
        AtRest("leave");
    }

    private static void Move(Window window, Point point)
    {
        window.MouseMove(point);
        window.UpdateLayout();
    }

    private static Color Solid(IBrush? brush) => (brush as ISolidColorBrush)?.Color ?? default;

    private static Color Blend(Color under, Color over, double opacity) => Color.FromRgb(
        (byte)Math.Round(under.R + (over.R - under.R) * opacity),
        (byte)Math.Round(under.G + (over.G - under.G) * opacity),
        (byte)Math.Round(under.B + (over.B - under.B) * opacity));

    private static Color Pixel(Window window, Point point)
    {
        window.UpdateLayout();
        using var frame = window.CaptureRenderedFrame()!;
        using var buffer = frame.Lock();
        var bgra = buffer.Format == Avalonia.Platform.PixelFormat.Bgra8888;
        Assert.True(bgra || buffer.Format == Avalonia.Platform.PixelFormat.Rgba8888, $"format {buffer.Format}");
        var scale = buffer.Size.Width / frame.Size.Width;
        var pixel = new byte[4];
        System.Runtime.InteropServices.Marshal.Copy(
            buffer.Address + (int)(point.Y * scale) * buffer.RowBytes + (int)(point.X * scale) * 4, pixel, 0, 4);
        return bgra ? Color.FromRgb(pixel[2], pixel[1], pixel[0]) : Color.FromRgb(pixel[0], pixel[1], pixel[2]);
    }
}
