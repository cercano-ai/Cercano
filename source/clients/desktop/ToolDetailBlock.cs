using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace Cercano.Desktop;

public sealed class ToolDetailDisplay
{
    internal ToolDetailDisplay(string text, IReadOnlyList<ToolDetailText.Segment>? segments = null) =>
        (Text, Segments) = (text, segments);

    internal string Text { get; }
    internal IReadOnlyList<ToolDetailText.Segment>? Segments { get; }
}

/// A selectable, wrapping-by-style text surface, never markdown or executable content.
public sealed class ToolDetailBlock : SelectableTextBlock
{
    public static readonly StyledProperty<ToolDetailDisplay?> DisplayProperty =
        AvaloniaProperty.Register<ToolDetailBlock, ToolDetailDisplay?>(nameof(Display));

    public ToolDetailDisplay? Display
    {
        get => GetValue(DisplayProperty);
        set => SetValue(DisplayProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DisplayProperty)
            SetContent(this, Display?.Text, Display?.Segments);
    }

    internal static void SetContent(SelectableTextBlock block, string? text, IReadOnlyList<ToolDetailText.Segment>? segments)
    {
        block.Inlines!.Clear();
        block.Text = segments == null ? text : null;
        if (segments == null) return;
        foreach (var segment in segments)
        {
            var run = new Run(segment.Text);
            if (segment.Role is { } role)
                run.Bind(TextElement.ForegroundProperty, new DynamicResourceExtension(role));
            block.Inlines.Add(run);
        }
    }
}
