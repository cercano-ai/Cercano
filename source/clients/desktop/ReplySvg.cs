using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;
using SkiaSharp;

namespace Cercano.Desktop;

/// Rasterizes a deliberately small, static SVG subset for transcript diagrams.
/// No browser, XML resolver, general CSS engine, or external resource loader.
internal static class ReplySvg
{
    private const int MaxBytes = 256 * 1024, MaxSide = 1600, MaxWork = 4096, MaxDepth = 24;
    private static readonly SemaphoreSlim RenderGate = new(1);
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";
    private static readonly XName XLink = XName.Get("href", "http://www.w3.org/1999/xlink");

    internal static async Task<SavedBlock?> ReadAsync(Func<SafeFileHandle?> open, CancellationToken token)
    {
        await RenderGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                try
                {
                    var bytes = ImagePaste.ReadFile(open(), MaxBytes, token);
                    if (bytes == null) return null;
                    using var reader = XmlReader.Create(new MemoryStream(bytes), new XmlReaderSettings
                    {
                        DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxBytes
                    });
                    var document = XDocument.Load(reader);
                    if (document.Root is not { } root || root.Name != Svg + "svg" ||
                        document.Nodes().Any(n => n is XProcessingInstruction)) return null;
                    return new SavedBlock("", "image/png", new Renderer(root, token).Render());
                }
                catch (Exception ex) when (ex is XmlException or IOException or InvalidDataException or
                    UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException or
                    System.Security.SecurityException or DllNotFoundException or EntryPointNotFoundException)
                { return null; }
            }, token).ConfigureAwait(false);
        }
        finally { RenderGate.Release(); }
    }

    private sealed class Renderer(XElement root, CancellationToken token)
    {
        private readonly Dictionary<string, XElement> ids = new(StringComparer.Ordinal);
        private readonly List<(string Key, string Declarations)> css = [];
        private int work;
        private int textBudget = 50_000;

        internal byte[] Render()
        {
            Validate(root, 0);
            var view = Attr(root, "viewBox") is { } v ? Values(v) : null;
            if (view is { Length: not 4 }) throw Invalid();
            var width = Num(root, "width", view?[2] ?? 0);
            var height = Num(root, "height", view?[3] ?? 0);
            if (width <= 0 || height <= 0 || view is not null && (view[2] < .001f || view[3] < .001f)) throw Invalid();
            var scale = Math.Min(1, MaxSide / Math.Max(width, height));
            using var surface = SKSurface.Create(new SKImageInfo((int)Math.Ceiling(width * scale),
                (int)Math.Ceiling(height * scale))) ?? throw Invalid();
            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);
            canvas.Scale(scale);
            if (view != null)
            {
                var fit = Math.Min(width / view[2], height / view[3]);
                canvas.Translate((width - fit * view[2]) / 2, (height - fit * view[3]) / 2);
                canvas.Scale(fit);
                canvas.Translate(-view[0], -view[1]);
            }
            Draw(canvas, root, new(SKColors.Black, null, 16, false, false, 0), 0);
            token.ThrowIfCancellationRequested();
            using var snapshot = surface.Snapshot();
            using var png = snapshot.Encode(SKEncodedImageFormat.Png, 100) ?? throw Invalid();
            return png.ToArray();
        }

        private void Step(int depth)
        {
            token.ThrowIfCancellationRequested();
            if (++work > MaxWork || depth > MaxDepth) throw Invalid();
        }

        private void Validate(XElement element, int depth)
        {
            Step(depth);
            var tag = element.Name.LocalName;
            if (element.Name.Namespace != Svg || tag is not ("svg" or "defs" or "style" or "title" or "desc" or
                "g" or "rect" or "circle" or "ellipse" or "line" or "text" or "tspan" or "use") ||
                tag == "svg" && depth != 0 || element.Nodes().Any(n => n is XProcessingInstruction)) throw Invalid();
            foreach (var a in element.Attributes())
            {
                if (a.IsNamespaceDeclaration) continue;
                if (a.Value.Length > 512) throw Invalid();
                if (a.Name == XLink || a.Name == "href")
                {
                    if (tag != "use" || a.Value.Length < 2 || a.Value[0] != '#' || !Identifier(a.Value[1..]))
                        throw Invalid();
                    continue;
                }
                if (a.Name.Namespace != XNamespace.None || a.Name.LocalName is not ("id" or "class" or "style" or
                    "width" or "height" or "viewBox" or "x" or "y" or "rx" or "ry" or "cx" or "cy" or "r" or
                    "x1" or "y1" or "x2" or "y2" or "transform" or "fill" or "stroke" or "font-size" or
                    "font-weight" or "font-family" or "letter-spacing")) throw Invalid();
                if (a.Name == "style") _ = Apply(default, a.Value);
            }
            if (Attr(element, "id") is { } id && (!Identifier(id) || !ids.TryAdd(id, element))) throw Invalid();
            if (tag == "style")
            {
                if (element.HasElements) throw Invalid();
                var rules = element.Value.Split('}');
                if (rules[^1].Trim().Length != 0) throw Invalid();
                foreach (var rule in rules.AsSpan()[..^1])
                {
                    var pair = rule.Split('{');
                    if (pair.Length != 2) throw Invalid();
                    var declarations = pair[1];
                    _ = Apply(default, declarations);
                    foreach (var key in pair[0].Split(',').Select(s => s.Trim()))
                    {
                        if (key != "text" && (key.Length < 2 || key[0] != '.' || !Identifier(key[1..])) || css.Count >= 64)
                            throw Invalid();
                        css.Add((key, declarations));
                    }
                }
            }
            foreach (var child in element.Elements()) Validate(child, depth + 1);
        }

        private void Draw(SKCanvas canvas, XElement e, Ink ink, int depth)
        {
            Step(depth);
            var tag = e.Name.LocalName;
            if (tag is "defs" or "style" or "title" or "desc") return;
            ink = Style(e, ink);
            canvas.Save();
            try
            {
                if (Attr(e, "transform") is { } transform)
                {
                    if (!transform.StartsWith("translate(", StringComparison.Ordinal) || !transform.EndsWith(')')) throw Invalid();
                    var offsets = Values(transform[10..^1]);
                    if (offsets.Length is not (1 or 2)) throw Invalid();
                    canvas.Translate(offsets[0], offsets.Length == 2 ? offsets[1] : 0);
                }
                var x = Num(e, "x"); var y = Num(e, "y");
                switch (tag)
                {
                    case "svg": case "g":
                        foreach (var child in e.Elements()) Draw(canvas, child, ink, depth + 1);
                        break;
                    case "use":
                        var href = (string?)e.Attribute(XLink) ?? Attr(e, "href");
                        if (href == null || !ids.TryGetValue(href[1..], out var target)) throw Invalid();
                        canvas.Translate(x, y);
                        Draw(canvas, target, ink, depth + 1); // Cycles and fanout share the work/depth budgets.
                        break;
                    case "rect":
                        var rect = SKRect.Create(x, y, Num(e, "width"), Num(e, "height"));
                        var rx = Num(e, "rx", Num(e, "ry"));
                        Paint(ink, p => canvas.DrawRoundRect(rect, rx, Num(e, "ry", rx), p));
                        break;
                    case "circle": case "ellipse":
                        var r = Num(e, "r");
                        Paint(ink, p => canvas.DrawOval(Num(e, "cx"), Num(e, "cy"), Num(e, "rx", r), Num(e, "ry", r), p));
                        break;
                    case "line":
                        Paint(ink with { Fill = null }, p => canvas.DrawLine(Num(e, "x1"), Num(e, "y1"), Num(e, "x2"), Num(e, "y2"), p));
                        break;
                    case "text": Text(canvas, e, ink, ref x, ref y, depth); break;
                    default: throw Invalid();
                }
            }
            finally { canvas.Restore(); }
        }

        private void Text(SKCanvas canvas, XElement e, Ink ink, ref float x, ref float y, int depth)
        {
            Step(depth);
            x = Num(e, "x", x); y = Num(e, "y", y);
            if (ink.Size is <= 0 or > 512) throw Invalid();
            using var face = SKTypeface.FromFamilyName(ink.Mono ? "monospace" : "sans-serif",
                ink.Bold ? SKFontStyle.Bold : SKFontStyle.Normal);
            using var font = new SKFont(face, ink.Size);
            using var paint = new SKPaint { IsAntialias = true, Color = ink.Fill ?? SKColors.Transparent };
            foreach (var node in e.Nodes())
            {
                if (node is XElement child)
                {
                    if (child.Name != Svg + "tspan") throw Invalid();
                    Text(canvas, child, Style(child, ink), ref x, ref y, depth + 1);
                }
                else if (node is XText text)
                {
                    textBudget -= text.Value.Length;
                    if (textBudget < 0) throw Invalid();
                    var value = text.Value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
                    if (ink.Spacing == 0)
                    {
                        canvas.DrawText(value, x, y, SKTextAlign.Left, font, paint);
                        x += font.MeasureText(value);
                    }
                    else foreach (var rune in value.EnumerateRunes())
                    {
                        var glyph = rune.ToString();
                        canvas.DrawText(glyph, x, y, SKTextAlign.Left, font, paint);
                        x += font.MeasureText(glyph) + ink.Spacing;
                    }
                }
            }
        }

        private Ink Style(XElement e, Ink ink)
        {
            foreach (var name in new[] { "fill", "stroke", "font-size", "font-weight", "font-family", "letter-spacing" })
                if (Attr(e, name) is { } value) ink = Property(ink, name, value);
            var classes = Attr(e, "class")?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
            foreach (var (key, declarations) in css)
                if (key == "text" && e.Name == Svg + "text") ink = Apply(ink, declarations);
            foreach (var (key, declarations) in css)
                if (key[0] == '.' && classes.Contains(key[1..])) ink = Apply(ink, declarations);
            return Attr(e, "style") is { } inline ? Apply(ink, inline) : ink;
        }
    }

    private static void Paint(Ink ink, Action<SKPaint> draw)
    {
        using var paint = new SKPaint { IsAntialias = true };
        if (ink.Fill is { } fill) { paint.Color = fill; draw(paint); }
        if (ink.Stroke is { } stroke)
        {
            paint.Color = stroke; paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = 1; draw(paint);
        }
    }

    private readonly record struct Ink(SKColor? Fill, SKColor? Stroke, float Size, bool Bold, bool Mono, float Spacing);
    private static Ink Apply(Ink ink, string declarations)
    {
        if (declarations.Length > 256) throw Invalid();
        foreach (var entry in declarations.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var i = entry.IndexOf(':');
            if (i < 1) throw Invalid();
            ink = Property(ink, entry[..i].Trim(), entry[(i + 1)..].Trim());
        }
        return ink;
    }

    private static Ink Property(Ink ink, string name, string value) => name switch
    {
        "fill" => ink with { Fill = Color(value) },
        "stroke" => ink with { Stroke = Color(value) },
        "font-size" => ink with { Size = Pixels(value) },
        "font-family" => ink with { Mono = Mono(value) },
        "font-weight" => ink with { Bold = value == "bold" || value != "normal" && Number(value) >= 600 },
        "letter-spacing" => ink with { Spacing = Pixels(value) },
        "font" when value.IndexOf(' ') is var split && split > 0 =>
            ink with { Size = Pixels(value[..split]), Mono = Mono(value[(split + 1)..]), Bold = false },
        _ => throw Invalid()
    };

    private static bool Mono(string fonts) => fonts.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or ' ' or ',')
        ? fonts.Split(',').Any(f => f.Trim() == "monospace") : throw Invalid();
    private static SKColor? Color(string value) => value switch
    {
        "none" => null, "black" => SKColors.Black, "white" => SKColors.White, "red" => SKColors.Red,
        "green" => SKColors.Green, "blue" => SKColors.Blue, "transparent" => SKColors.Transparent,
        _ when value.StartsWith('#') && value.Length is 4 or 7 && SKColor.TryParse(value, out var color) => color,
        _ => throw Invalid()
    };
    private static bool Identifier(string s) => s.Length is > 0 and <= 128 &&
        s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static float[] Values(string s) => s.Split([' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries)
        .Select(Number).ToArray();
    private static float Pixels(string s) => Number(s.EndsWith("px", StringComparison.Ordinal) ? s[..^2] : s);
    private static float Number(string s) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
        float.IsFinite(value) && Math.Abs(value) <= 100_000 ? value : throw Invalid();
    private static float Num(XElement e, string name, float fallback = 0) => Attr(e, name) is { } s ? Number(s) : fallback;
    private static string? Attr(XElement e, string name) => (string?)e.Attribute(name);
    private static InvalidDataException Invalid() => new("Unsupported SVG diagram.");
}
