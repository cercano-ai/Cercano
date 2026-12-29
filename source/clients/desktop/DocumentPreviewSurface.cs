using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Cercano.Desktop;

/// State kept by the tab, independent of the window's currently visible surface.
public sealed class DocumentPreview
{
    internal DocumentPreview(string folder, WorkspaceDocument document, Vector offset = default)
    {
        Folder = folder;
        Document = document;
        Offset = offset;
        PendingLine = document.Line;
    }

    internal string Folder { get; }
    internal WorkspaceDocument Document { get; }
    internal Vector Offset { get; set; }
    internal int? PendingLine { get; set; }
    internal event Action? Navigate;

    internal void GoToLine(int line)
    {
        PendingLine = line;
        Navigate?.Invoke();
    }
}

public sealed class DocumentPreviewSurface : ContentControl
{
    public static readonly StyledProperty<DocumentPreview?> DocumentProperty =
        AvaloniaProperty.Register<DocumentPreviewSurface, DocumentPreview?>(nameof(Document));

    public DocumentPreview? Document
    {
        get => GetValue(DocumentProperty);
        set => SetValue(DocumentProperty, value);
    }

    private DocumentPreview? current;
    private ScrollViewer? viewer;
    private Control? body;
    private string text = "";
    private bool restoring;
    private Func<Vector>? target;

    /// False for a second view of a document, which must not move the tab's own position.
    public bool TracksPosition { get; set; } = true;

    internal bool HasSelection => viewer != null && viewer.GetVisualDescendants().OfType<SelectableTextBlock>()
        .Any(t => t.SelectionStart != t.SelectionEnd);

    /// The block at the top of the view and how far into it, which survives rewrapping at another width.
    internal (int Block, double Fraction, Vector Offset)? Place
    {
        get
        {
            if (viewer == null) return null;
            var offset = viewer.Offset;
            if (offset.Y <= Inset || body is not StackPanel { Children.Count: > 0 } panel) return (-1, 0, offset);
            var y = offset.Y - Inset;
            var index = panel.Children.Count - 1;
            while (index > 0 && panel.Children[index].Bounds.Y > y) index--;
            var bounds = panel.Children[index].Bounds;
            return (index, bounds.Height > 0 ? (y - bounds.Y) / bounds.Height : 0, offset);
        }
    }

    internal void GoTo((int Block, double Fraction, Vector Offset) place) => ScheduleRestore(() =>
        place.Block >= 0 && body is StackPanel panel && place.Block < panel.Children.Count &&
        panel.Children[place.Block].Bounds is var bounds
            ? new Vector(0, bounds.Y + place.Fraction * bounds.Height + Inset) : place.Offset);

    internal void GoTo(Vector offset) => ScheduleRestore(() => offset);

    private const double Inset = 14;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DocumentProperty) ShowDocument();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ShowDocument();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ClearDocument();
        base.OnDetachedFromVisualTree(e);
    }

    private void ClearDocument()
    {
        if (current != null) current.Navigate -= ScheduleRestore;
        if (viewer != null)
        {
            viewer.LayoutUpdated -= RestorePosition;
            viewer.ScrollChanged -= NotePosition;
        }
        current = null;
        viewer = null;
        body = null;
        target = null;
        Content = null;
    }

    private void ShowDocument()
    {
        if (ReferenceEquals(Document, current)) return;
        ClearDocument();
        if (!this.IsAttachedToVisualTree() || Document is not { } document) return;
        current = document;
        text = document.Document.Text.Replace("\r\n", "\n").Replace('\r', '\n');
        body = document.Document.IsMarkdown ? TranscriptTemplate.RenderDocument(text) : SourceBlock(document.Document.Path, text);
        viewer = new ScrollViewer
        {
            HorizontalScrollBarVisibility = document.Document.IsMarkdown
                ? Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled : Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = new Border { Padding = new Thickness(Inset), Background = Brushes.Transparent, Child = body }
        };
        viewer.ScrollChanged += NotePosition;
        current.Navigate += ScheduleRestore;
        ScheduleRestore();
        Content = viewer;
    }

    private static ToolDetailBlock SourceBlock(string path, string source)
    {
        var language = ToolSourceText.ForPath(path);
        return new ToolDetailBlock
        {
            FontFamily = new FontFamily("Menlo, Consolas, monospace"),
            FontSize = 13,
            TextWrapping = TextWrapping.NoWrap,
            HorizontalAlignment = HorizontalAlignment.Left,
            Display = new ToolDetailDisplay(source, language.Length != 0 ? ToolSourceText.Source(source, language) : null)
        };
    }

    private void NotePosition(object? sender, ScrollChangedEventArgs e)
    {
        if (TracksPosition && !restoring && current != null && viewer != null && viewer.IsEffectivelyVisible)
            current.Offset = viewer.Offset;
    }

    private void ScheduleRestore() => ScheduleRestore(null);

    private void ScheduleRestore(Func<Vector>? position)
    {
        if (viewer == null) return;
        target = position;
        restoring = true;
        viewer.LayoutUpdated -= RestorePosition;
        viewer.LayoutUpdated += RestorePosition;
        viewer.InvalidateArrange();
    }

    private void RestorePosition(object? sender, EventArgs e)
    {
        if (current == null || viewer == null || body == null || !viewer.IsEffectivelyVisible || viewer.Viewport.Height <= 0)
            return;
        viewer.LayoutUpdated -= RestorePosition;
        var offset = target?.Invoke() ?? current.Offset;
        target = null;
        if (current.PendingLine is { } line)
        {
            var index = LineStartIndex(text, line);
            var y = body is ToolDetailBlock source
                ? source.TextLayout.HitTestTextPosition(index).Y
                : MarkdownBlockTop(body, index);
            offset = new Vector(0, y + Inset); // content inset above the document body
            if (TracksPosition) current.PendingLine = null;
        }
        viewer.Offset = offset;
        if (TracksPosition) current.Offset = viewer.Offset;
        restoring = false;
    }

    private static int LineStartIndex(string text, int line)
    {
        var start = 0;
        for (var n = 1; n < line; n++)
        {
            var end = text.IndexOf('\n', start);
            if (end < 0) break; // Beyond EOF: use the last available line.
            start = end + 1;
        }
        return start;
    }

    // RenderDocument produces one top-level control per rendered block. Markdown
    // soft lines may collapse into a paragraph, so navigate to the containing block.
    private double MarkdownBlockTop(Control rendered, int lineStart)
    {
        if (lineStart == 0 || rendered is not StackPanel { Children.Count: > 0 } panel) return 0;
        var end = text.IndexOf('\n', lineStart);
        // Include a possible table delimiter immediately below the target header.
        var nextEnd = end < 0 ? -1 : text.IndexOf('\n', end + 1);
        var prefixEnd = end < 0 ? text.Length : end;
        var blocks = MarkdownText.Parse(text[..prefixEnd]);
        if (end >= 0 && MarkdownText.Parse(text[..(nextEnd < 0 ? text.Length : nextEnd)]) is { Count: > 0 } next &&
            next.Count == blocks.Count && next[^1] is MarkdownTable)
            blocks = next;
        var index = Math.Clamp(blocks.Count - 1, 0, panel.Children.Count - 1);
        return panel.Children[index].Bounds.Y;
    }
}
