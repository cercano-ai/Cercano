using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// The transcript's assistant header (orange ▒▒ checkerboard logo + CERCANO wordmark)
// must be optically centered: the shade glyphs fill the whole font cell (ascent to
// descent) while the capitals sit on the baseline, so a naive single line puts the
// logo's center below the wordmark's. Measured from rendered ink, not layout boxes.
public class AssistantHeaderAlignmentWindowTests
{
    [AvaloniaFact]
    public void CheckerboardLogoAndWordmarkInkShareOneVerticalCenter()
    {
        var rows = new TranscriptRows();
        rows.Append(new("u", TranscriptKind.User, "go"));
        rows.Append(new("x", TranscriptKind.Assistant, "Reply."));
        var transcript = new TranscriptControl(rows);
        var window = new Window { Width = 640, Height = 400, Content = new ScrollViewer { Content = transcript } };
        window.Show();
        try
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var header = transcript.GetVisualDescendants().OfType<Grid>()
                .Single(p => p.Classes.Contains("assistant-header") && p.IsEffectivelyVisible);
            using var frame = window.CaptureRenderedFrame()!;
            var px = Pixels(frame);
            var origin = header.TranslatePoint(new Point(0, 0), window)!.Value;
            var box = new Rect(origin, header.Bounds.Size).Inflate(new Thickness(0, 6));
            var bg = px.At(new Point(box.Right + 40, box.Center.Y));
            // Columns of orange ink, split into the logo run and the wordmark run by the widest gap.
            var cols = InkColumns(px, box, bg);
            Assert.NotEmpty(cols);
            var gapAt = 0; var gap = 0;
            for (var i = 1; i < cols.Count; i++)
                if (cols[i] - cols[i - 1] > gap) (gap, gapAt) = (cols[i] - cols[i - 1], i);
            Assert.True(gap > 1, "no gap between logo and wordmark");
            var logo = InkRows(px, box, bg, cols[0], cols[gapAt - 1]);
            var word = InkRows(px, box, bg, cols[gapAt], cols[^1]);
            var report = $"scale={px.Scale} logo x{cols[0]}-{cols[gapAt - 1]} y{logo.Top}-{logo.Bottom} c={logo.Center:F1}; " +
                         $"wordmark x{cols[gapAt]}-{cols[^1]} y{word.Top}-{word.Bottom} c={word.Center:F1} (device px)";
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "cercano-assistant-header.txt"), report);
            Assert.True(Math.Abs(logo.Center - word.Center) <= 0.5 * px.Scale, report);
            // Visible text and continuity are unchanged: still one "▒▒  CERCANO" header.
            Assert.Equal("▒▒  CERCANO", string.Concat(header.Children.OfType<TextBlock>().Select(t => t.Text)));
            Assert.All(header.Children.OfType<TextBlock>(), t => Assert.Equal(15, t.FontSize));
        }
        finally { window.Close(); }
    }

    private readonly record struct Span(int Top, int Bottom)
    {
        public double Center => (Top + Bottom) / 2.0;
    }

    private static bool IsInk(Color c, Color bg) =>
        Math.Abs(c.R - bg.R) + Math.Abs(c.G - bg.G) + Math.Abs(c.B - bg.B) > 90;

    private static List<int> InkColumns(PixelGrid px, Rect box, Color bg)
    {
        var list = new List<int>();
        var (y0, y1) = ((int)(box.Top * px.Scale), (int)(box.Bottom * px.Scale));
        for (var x = (int)(box.Left * px.Scale); x < (int)(box.Right * px.Scale); x++)
            for (var y = y0; y < y1; y++)
                if (IsInk(px.Raw(x, y), bg)) { list.Add(x); break; }
        return list;
    }

    private static Span InkRows(PixelGrid px, Rect box, Color bg, int x0, int x1)
    {
        int top = int.MaxValue, bottom = int.MinValue;
        for (var y = (int)(box.Top * px.Scale); y < (int)(box.Bottom * px.Scale); y++)
            for (var x = x0; x <= x1; x++)
                if (IsInk(px.Raw(x, y), bg)) { top = Math.Min(top, y); bottom = Math.Max(bottom, y + 1); break; }
        return new(top, bottom);
    }

    private sealed record PixelGrid(byte[] Data, int Width, int Stride, double Scale)
    {
        public Color At(Point p) => Raw((int)(p.X * Scale), (int)(p.Y * Scale));
        public Color Raw(int x, int y)
        {
            var i = y * Stride + x * 4;
            return Color.FromRgb(Data[i + 2], Data[i + 1], Data[i]); // BGRA
        }
    }

    private static PixelGrid Pixels(WriteableBitmap frame)
    {
        using var buffer = frame.Lock();
        var data = new byte[buffer.RowBytes * buffer.Size.Height];
        System.Runtime.InteropServices.Marshal.Copy(buffer.Address, data, 0, data.Length);
        return new(data, buffer.Size.Width, buffer.RowBytes, buffer.Size.Width / frame.Size.Width);
    }
}
