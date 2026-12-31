using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Contrast measured on rendered pixels, for every built-in theme, action kind and state.
public sealed class ActionButtonContrastTests
{
    public static TheoryData<string> Themes => new(Palette.Names);

    [AvaloniaTheory]
    [MemberData(nameof(Themes))]
    public void EveryStateIsReadable(string theme)
    {
        var failures = new List<string>();
        foreach (var surface in new[] { "Deep", "Surface", "Canvas" })
            foreach (var kind in Enum.GetValues<ActionKind>())
                Measure(theme, surface, kind, failures);
        Assert.True(failures.Count == 0, $"[{theme}]\n" + string.Join("\n", failures));
    }

    private static void Measure(string theme, string surface, ActionKind kind, List<string> failures)
    {
        var button = new Button { Content = "MMMM", FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center }.As(kind);
        var window = new Window { Width = 200, Height = 120, Content = button };
        window.Bind(Window.BackgroundProperty, new DynamicResourceExtension(surface));
        window.Show();
        try
        {
            Palette.Apply(window, theme);
            window.UpdateLayout();
            var origin = button.TranslatePoint(default, window)!.Value;
            var size = button.Bounds.Size;
            var center = origin + new Point(size.Width / 2, size.Height / 2);

            void Check(string state, double minimum, bool outline = true)
            {
                window.UpdateLayout();
                // Measure the settled frame at the button's rendered geometry: a render transform still animating
                // (such as Fluent's pressed shrink) made a fixed sample point pass or fail with machine load.
                Settle(button);
                var toWindow = button.TransformToVisual(window)!.Value;
                Point At(double x, double y) => new Point(x, y).Transform(toWindow);
                using var frame = new Frame(window);
                var page = frame.At(new Point(3, 3));
                var border = frame.At(At(0.5, size.Height / 2));
                var fill = frame.At(At(size.Width - 5, size.Height / 2));
                var ink = 1.0;
                for (var y = 5.0; y < size.Height - 5; y++)
                    for (var x = 12.0; x < size.Width - 12; x++)
                        ink = Math.Max(ink, Contrast(frame.At(At(x, y)), fill));
                var where = $"{surface} {kind} {state}: page={page} border={border} fill={fill}";
                if (ink < minimum) failures.Add($"{where} ink contrast {ink:F2} < {minimum}");
                // Primary hover is a solid fill with its own readable label, so its outline is not measured.
                if (outline && kind != ActionKind.Primary && Contrast(border, page) < 3) failures.Add($"{where} outline contrast {Contrast(border, page):F2} < 3");
                // True red: strong, with green and blue about equal (pink and crimson lean toward blue).
                if (outline && kind == ActionKind.Danger && (border.R - Math.Max(border.G, border.B) < 130 || Math.Abs(border.G - border.B) > 10))
                    failures.Add($"{where} is not a true red");
            }

            Check("rest", 4.5);
            window.MouseMove(center);
            Assert.True(button.IsPointerOver);
            Check("hover", 4.5);
            window.MouseMove(new Point(1, 1));

            // Before the press: a pointer press takes focus without the keyboard ring.
            Assert.True(button.Focus(NavigationMethod.Tab));
            Check("focus", 4.5);
            using (var frame = new Frame(window))
            {
                var ring = Contrast(frame.At(new Point(origin.X - 2, center.Y)), frame.At(new Point(3, 3)));
                if (ring < 3) failures.Add($"{surface} {kind} focus ring contrast {ring:F2} < 3");
            }

            window.MouseMove(center);
            window.MouseDown(center, MouseButton.Left);
            Assert.True(button.IsPressed);
            Check("pressed", 4.5);
            window.MouseUp(center, MouseButton.Left);
            window.MouseMove(new Point(1, 1));

            button.IsEnabled = false;
            Check("disabled", 3, outline: false);
        }
        finally { window.Close(); }
    }

    // Runs render ticks until the render transform stops changing (transitions finished), bounded at ~2 s.
    private static void Settle(Button button)
    {
        Matrix? last = null;
        for (var i = 0; i < 100; i++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            var now = button.RenderTransform?.Value ?? Matrix.Identity;
            if (last == now) return;
            last = now;
            Thread.Sleep(20);
        }
    }

    internal static double Contrast(Color a, Color b)
    {
        static double Channel(byte value)
        {
            var c = value / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private sealed class Frame : IDisposable
    {
        private readonly Avalonia.Media.Imaging.WriteableBitmap bitmap;
        private readonly Avalonia.Platform.ILockedFramebuffer buffer;

        public Frame(Window window)
        {
            bitmap = window.CaptureRenderedFrame()!;
            buffer = bitmap.Lock();
        }

        public Color At(Point point)
        {
            var scale = buffer.Size.Width / bitmap.Size.Width;
            var pixel = new byte[4];
            System.Runtime.InteropServices.Marshal.Copy(
                buffer.Address + (int)(point.Y * scale) * buffer.RowBytes + (int)(point.X * scale) * 4, pixel, 0, 4);
            return buffer.Format == Avalonia.Platform.PixelFormat.Bgra8888
                ? Color.FromRgb(pixel[2], pixel[1], pixel[0]) : Color.FromRgb(pixel[0], pixel[1], pixel[2]);
        }

        public void Dispose() { buffer.Dispose(); bitmap.Dispose(); }
    }
}
