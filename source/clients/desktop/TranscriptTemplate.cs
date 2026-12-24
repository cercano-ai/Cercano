using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Cercano.Desktop;

internal sealed class TranscriptTemplate : Border
{
    private readonly SelectableTextBlock body = new()
    {
        FontSize = 16, LineHeight = 25, TextWrapping = TextWrapping.Wrap
    };
    private ToggleButton? detailToggle;

    public long Measures { get; private set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        Measures++;
        return base.MeasureOverride(availableSize);
    }

    public void Update(TranscriptRow row)
    {
        body.Text = row.Text;
        if (detailToggle != null) detailToggle.Content = row.Expanded ? "▾" : "▸";
        // The virtualizer needs the new height in this measure pass, before
        // Avalonia's deferred child layout queue has propagated up the tree.
        Child?.InvalidateMeasure();
        InvalidateMeasure();
    }

    public TranscriptTemplate(TranscriptRow row)
    {
        Margin = new(24, 9);
        MinHeight = 25;
        var (heading, accent) = row.Kind switch
        {
            TranscriptKind.User => ("▶ YOU", "Lime"),
            TranscriptKind.Tool => ("TOOL", "Lime"),
            TranscriptKind.Warning => ("⚠  Warning", "Warning"),
            TranscriptKind.Error => ("⚠  Error", "Error"),
            TranscriptKind.Info => ("ⓘ  Info", "Cyan"),
            TranscriptKind.Attachment => ("Attachment", "Attachment"),
            TranscriptKind.Recap => ("recap", "Lime"),
            _ => (null, "Body")
        };
        var ink = row.Kind switch
        {
            TranscriptKind.User => "Strong",
            TranscriptKind.Info => "Muted",
            TranscriptKind.Recap => "Gold",
            TranscriptKind.Attachment => "Attachment",
            _ => "Body"
        };
        body.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(ink));
        Update(row);
        if (row.Kind is TranscriptKind.User or TranscriptKind.Code)
        {
            Bind(BackgroundProperty, new DynamicResourceExtension(row.Kind == TranscriptKind.User ? "Navy" : "Surface"));
            Padding = new(14);
            CornerRadius = new(6);
        }
        if (row.Kind is TranscriptKind.Warning or TranscriptKind.Error or TranscriptKind.Info)
        {
            Bind(BorderBrushProperty, new DynamicResourceExtension(accent));
            BorderThickness = new(3, 0, 0, 0);
            Padding = new(13, 2, 0, 2);
            body.FontSize = 15;
            body.LineHeight = 21;
        }
        if (row.Kind == TranscriptKind.Code ||
            (row.Kind == TranscriptKind.Tool && row.ToolUseId != null))
            body.FontFamily = "Menlo, Consolas, monospace";
        if (row.Kind == TranscriptKind.Recap) body.FontStyle = FontStyle.Italic;
        if (heading == null) Child = body;
        else
        {
            var label = new TextBlock
            {
                Text = heading, FontFamily = "Menlo, Consolas, monospace",
                FontSize = row.Kind == TranscriptKind.User ? 12 : 14
            };
            label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(accent));
            var stack = new StackPanel { Spacing = row.Kind == TranscriptKind.User ? 8 : 4, Children = { label } };
            Child = stack;
            if (row.Kind == TranscriptKind.Tool && row.ToolUseId != null)
            {
                detailToggle = new ToggleButton
                {
                    Content = row.Expanded ? "▾" : "▸",
                    FontFamily = new FontFamily("Menlo, Consolas, monospace"),
                    FontSize = 12,
                    Padding = new(6, 0),
                    MinWidth = 0,
                    MinHeight = 0
                };
                detailToggle.Bind(ToggleButton.ForegroundProperty, new DynamicResourceExtension(accent));
                Avalonia.Automation.AutomationProperties.SetName(detailToggle, "Toggle tool detail");
                detailToggle.IsChecked = row.Expanded;
                detailToggle.Click += (_, _) =>
                {
                    var expand = !row.Expanded;
                    if (row.ToggleDetail is { } toggle) toggle(row, expand);
                    else if (TopLevel.GetTopLevel(detailToggle) is MainWindow { DataContext: WorkspaceViewModel vm })
                        vm.RequestToolDetail(row, expand);
                };
                stack.Children.Insert(0, detailToggle);
            }
            if (row.Blocks is not { } blocks) { stack.Children.Add(body); return; }
            for (int i = 0; i < blocks.Count; i++)
            {
                var block = blocks[i];
                if (block.Data == null)
                {
                    var text = new SelectableTextBlock { Text = block.Text, FontSize = 16, LineHeight = 25, TextWrapping = TextWrapping.Wrap };
                    text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(ink));
                    stack.Children.Add(text);
                    if (SavedBlocks.NeedsReplacement(block))
                    {
                        var replace = new Button { Content = "Attach replacement to draft…" };
                        replace.Click += (_, args) =>
                        {
                            if (TopLevel.GetTopLevel(replace) is MainWindow { DataContext: WorkspaceViewModel { ShowComposer: true } } window)
                                window.ChooseImages(replace, args);
                        };
                        stack.Children.Add(replace);
                    }
                    continue;
                }
                var index = i;
                var button = new Button { Content = new ImageSurface { Thumbnail = true, Block = block, Width = 156, Height = 104, IsHitTestVisible = false } };
                Avalonia.Automation.AutomationProperties.SetName(button, "Preview attached image");
                button.Click += (_, _) => row.OpenImage(index);
                stack.Children.Add(button);
            }
        }
    }
}
