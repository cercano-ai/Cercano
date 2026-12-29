using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Cercano.Desktop;

// Port of cli/internal/banner/{banner,anim}.go. Time is independent of layout
// and of the repaint timer: stopping the timer never pauses or restarts the sweep.
internal static class ChatBanner
{
    internal const int Columns = 62, WordmarkColumns = 28;
    internal const string Top = "█▀▀ █▀▀ █▀█ █▀▀ █▀█ █▄ █ █▀█";
    internal const string Bottom = "█▄▄ ██▄ █▀▄ █▄▄ █▀█ █ ▀█ █▄█";
    internal const string Tagline = "local-first ai coprocessor";
    internal static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(33);

    internal static double SweepHead(TimeSpan elapsed)
    {
        var phase = Math.Max(0, elapsed.Ticks) % (2400 * TimeSpan.TicksPerMillisecond);
        return phase >= 1400 * TimeSpan.TicksPerMillisecond ? double.PositiveInfinity
            : -6 + phase / (1400.0 * TimeSpan.TicksPerMillisecond) * (WordmarkColumns + 12);
    }

    internal static Color CellColor(Color primary, Color bright, Color peak, double head, int row, int column)
    {
        var distance = Math.Abs(column - (head + (row == 0 ? 0.5 : -0.5)));
        if (distance >= 5) return primary;
        var k = 1 - distance / 5;
        return k < 0.5 ? Lerp(primary, bright, k * 2) : Lerp(bright, peak, (k - 0.5) * 2);
    }

    private static Color Lerp(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    internal static readonly string? BuildVersion = DisplayVersion(typeof(ChatBanner).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    internal static string? DisplayVersion(string? version)
    {
        // The SDK supplies 1.0.0 when nothing was stamped. Don't advertise it as a release.
        var label = version?.Split('+', 2)[0];
        return label is null or "" or "1.0.0" ? null : label.StartsWith('v') ? label : "v" + label;
    }

    internal static readonly (string Role, string Key)[] Roles =
    [
        ("primary", "BannerPrimary"), ("bright", "BannerBright"), ("wordmark_peak", "BannerPeak"),
        ("accent", "BannerAccent"), ("muted", "BannerMuted"), ("info", "BannerInfo"), ("border_dim", "BannerBorder"),
    ];
}

/// <summary>Paint only; no text or row participates in selection, find or clipboard.</summary>
internal sealed class ChatBannerView : Control
{
    private const double Cell = 8, Line = 16, PaddingX = 16, PaddingY = 8;
    private static readonly Typeface Face = new("Menlo, Consolas, monospace");
    private readonly Func<TimeSpan> elapsed;
    private readonly string? version, model;
    private readonly DispatcherTimer ticker = new(DispatcherPriority.Render) { Interval = ChatBanner.TickInterval };
    private readonly List<Visual> ancestors = new();
    private Window? window;
    private bool attached, placed, compact, obscured;
    private double columns;
    private static readonly StyledProperty<IBrush?>[] Ink = new StyledProperty<IBrush?>[ChatBanner.Roles.Length];
    private static readonly Dictionary<string, string> DefaultColors = ThemeRoles.Builtin("cr4k3r_j4x");

    static ChatBannerView()
    {
        for (var i = 0; i < Ink.Length; i++)
            Ink[i] = AvaloniaProperty.Register<ChatBannerView, IBrush?>(ChatBanner.Roles[i].Key);
        AffectsRender<ChatBannerView>(Ink);
    }

    internal ChatBannerView(Func<TimeSpan> elapsed, string? version, string? model = null)
    {
        this.elapsed = elapsed;
        this.version = version;
        this.model = model;
        IsHitTestVisible = false;
        ClipToBounds = true;
        for (var i = 0; i < Ink.Length; i++)
            this.Bind(Ink[i], new DynamicResourceExtension(ChatBanner.Roles[i].Key));
        ticker.Tick += (_, _) => { Ticks++; InvalidateVisual(); };
    }

    internal long Ticks { get; private set; }
    internal bool TickerRunning => ticker.IsEnabled;
    internal bool Compact => compact;
    internal double Head => ChatBanner.SweepHead(elapsed());

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attached = true;
        window = TopLevel.GetTopLevel(this) as Window;
        ancestors.AddRange(this.GetVisualAncestors());
        foreach (var ancestor in ancestors) ancestor.PropertyChanged += VisibilityChanged;
        RefreshTicker();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        attached = false;
        placed = false;
        foreach (var ancestor in ancestors) ancestor.PropertyChanged -= VisibilityChanged;
        ancestors.Clear();
        window = null;
        RefreshTicker();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty) RefreshTicker();
    }

    private void VisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty)
            Dispatcher.UIThread.Post(RefreshTicker, DispatcherPriority.Render);
    }

    internal void SetInViewport(bool value)
    {
        placed = value;
        RefreshTicker();
    }

    internal void SetObscured(bool value)
    {
        obscured = value;
        RefreshTicker();
    }

    private void RefreshTicker()
    {
        if (attached && placed && !compact && !obscured && IsEffectivelyVisible && window?.WindowState != WindowState.Minimized)
        {
            if (ticker.IsEnabled) return;
            InvalidateVisual();
            ticker.Start();
        }
        else ticker.Stop();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // CLI status grows the box; switch to the unanimated one-liner if that box won't fit.
        var statusWidth = Status(false).Sum(part => Text(part.Text, Brushes.Transparent).WidthIncludingTrailingWhitespace);
        columns = Math.Max(ChatBanner.Columns, Math.Ceiling(statusWidth / Cell) + 6);
        compact = availableSize.Width < PaddingX * 2 + columns * Cell;
        return new(availableSize.Width, PaddingY * 2 + Line * (compact ? 1 : 8));
    }

    private IBrush Brush(int ink) => GetValue(Ink[ink]) ?? new SolidColorBrush(Color.Parse(DefaultColors[ChatBanner.Roles[ink].Role]));
    private Color ColorAt(int ink) => ((ISolidColorBrush)Brush(ink)).Color;
    private static FormattedText Text(string value, IBrush brush) =>
        new(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, 13, brush);

    private IEnumerable<(string Text, int Ink)> Status(bool fallback)
    {
        if (fallback)
        {
            yield return ("CERCANO", 3);
            yield return (" · " + ChatBanner.Tagline, 4);
        }
        else
        {
            yield return ("▶ ", 4);
            yield return (ChatBanner.Tagline, 0);
        }
        if (!string.IsNullOrEmpty(version))
        {
            yield return (fallback ? " · " : "     · ", 4);
            yield return (version, 5);
        }
        if (!fallback && !string.IsNullOrEmpty(model))
        {
            yield return (" · ", 4);
            yield return (model, 3);
        }
    }

    public override void Render(DrawingContext context)
    {
        var x = PaddingX;
        if (!compact)
        {
            // Draw the CLI double-line box and heavy rail in terminal cells,
            // avoiding seams and inconsistent fallback-font box glyph metrics.
            var pen = new Pen(Brush(6));
            for (int i = -1; i <= 1; i += 2)
            {
                var left = PaddingX + Cell / 2 + i;
                var right = PaddingX + (columns - 0.5) * Cell - i;
                var top = PaddingY + Line / 2 + i;
                var bottom = PaddingY + 7.5 * Line - i;
                context.DrawLine(pen, new(left, top), new(right, top));
                context.DrawLine(pen, new(left, bottom), new(right, bottom));
                context.DrawLine(pen, new(left, top), new(left, bottom));
                context.DrawLine(pen, new(right, top), new(right, bottom));
            }
            x += 3 * Cell;
            context.FillRectangle(Brush(3), new(x, PaddingY + 5.5 * Line - 1, (columns - 6) * Cell, 2));
            var head = Head;
            var primary = ColorAt(0);
            var bright = ColorAt(1);
            var peak = ColorAt(2);
            for (var row = 0; row < 2; row++)
            {
                var wordmark = row == 0 ? ChatBanner.Top : ChatBanner.Bottom;
                for (var col = 0; col < wordmark.Length; col++)
                {
                    var glyph = wordmark[col];
                    if (glyph == ' ') continue;
                    var color = ChatBanner.CellColor(primary, bright, peak, head, row, col);
                    var y = PaddingY + (row + 2) * Line + (glyph == '▄' ? Line / 2 : 0);
                    context.FillRectangle(new SolidColorBrush(color), new(x + col * Cell, y, Cell, glyph == '█' ? Line : Line / 2));
                }
            }
        }
        foreach (var part in Status(compact))
        {
            var text = Text(part.Text, Brush(part.Ink));
            context.DrawText(text, new(x, PaddingY + (compact ? 0 : 6 * Line)));
            x += text.WidthIncludingTrailingWhitespace;
        }
    }
}
