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
            Content = new Border { Padding = new Thickness(14), Child = body }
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
        if (!restoring && current != null && viewer != null && viewer.IsEffectivelyVisible)
            current.Offset = viewer.Offset;
    }

    private void ScheduleRestore()
    {
        if (viewer == null) return;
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
        var offset = current.Offset;
        if (current.PendingLine is { } line)
        {
            var index = LineStartIndex(text, line);
            var y = body is ToolDetailBlock source
                ? source.TextLayout.HitTestTextPosition(index).Y
                : MarkdownBlockTop(body, index);
            offset = new Vector(0, y + 14); // content inset above the document body
            current.PendingLine = null;
        }
        viewer.Offset = offset;
        current.Offset = viewer.Offset;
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
