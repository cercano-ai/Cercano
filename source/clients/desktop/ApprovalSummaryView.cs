using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Cercano.Desktop;

/// Readable summary above the decision buttons for requests without a native review.
public sealed class ApprovalSummaryView : StackPanel
{
    // Scroll areas and their heights in the smallest and in a roomy window.
    private readonly List<(ScrollViewer Area, double Small, double Full)> areas = [];
    private TopLevel? host;

    public ApprovalSummaryView()
    {
        Spacing = 6;
        DataContextChanged += (_, _) => Show((DataContext as ToolPrompt)?.Summary);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        host = TopLevel.GetTopLevel(this);
        if (host != null) host.PropertyChanged += HostChanged;
        FitAreas();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (host != null) host.PropertyChanged -= HostChanged;
        host = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void HostChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TopLevel.ClientSizeProperty) FitAreas();
    }

    // A long request must not push the composer out of a short window.
    private void FitAreas()
    {
        var room = Math.Clamp(((host?.ClientSize.Height ?? 860) - 650) / 210, 0, 1);
        foreach (var (area, small, full) in areas) area.MaxHeight = small + (full - small) * room;
    }

    private void Show(ApprovalSummary? summary)
    {
        Children.Clear();
        areas.Clear();
        IsVisible = summary != null;
        if (summary == null) return;
        Children.Add(Text(summary.Tool, "Muted", 13));
        if (summary.Notice != null) Children.Add(Text(summary.Notice, "Gold"));
        if (summary.Warning != null) Children.Add(Scroll(Text(summary.Warning, "Body"), 48, 100));

        var sections = new StackPanel { Spacing = 6, IsVisible = summary.Sections.Count != 0 };
        foreach (var section in summary.Sections)
        {
            var group = new StackPanel { Spacing = 1 };
            group.Children.Add(Text(section.Label, "Chat", 13, FontWeight.SemiBold));
            if (section.Text != null) group.Children.Add(Text(section.Text, "Body"));
            foreach (var bullet in section.Bullets ?? [])
            {
                var item = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                item.Children.Add(Text("•", "Muted"));
                var body = Text(bullet, "Body");
                body.Margin = new Thickness(8, 0, 0, 0);
                Grid.SetColumn(body, 1);
                item.Children.Add(body);
                group.Children.Add(item);
            }
            sections.Children.Add(group);
        }
        if (summary.Exact == null)
        {
            if (sections.IsVisible) Children.Add(Scroll(sections, 64, 160));
            return;
        }

        // The exact request replaces the summary in place, so the buttons stay on screen.
        var exact = Text(summary.Exact, "Body");
        exact.IsVisible = false;
        var area = Scroll(new Panel { Children = { sections, exact } }, 110, 160);
        var toggle = new ToggleButton
        {
            Content = "▸ Exact request", HorizontalAlignment = HorizontalAlignment.Left,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(6, 2)
        };
        toggle.Bind(ToggleButton.ForegroundProperty, new DynamicResourceExtension("Lime"));
        AutomationProperties.SetName(toggle, "Exact request");
        toggle.IsCheckedChanged += (_, _) =>
        {
            exact.IsVisible = toggle.IsChecked == true;
            sections.IsVisible = !exact.IsVisible && summary.Sections.Count != 0;
            toggle.Content = exact.IsVisible ? "▾ Exact request" : "▸ Exact request";
            area.Offset = default;
        };
        Children.Add(area);
        Children.Add(toggle);
    }

    private ScrollViewer Scroll(Control content, double small, double full)
    {
        var area = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        areas.Add((area, small, full));
        FitAreas();
        return area;
    }

    private static SelectableTextBlock Text(string value, string role, double size = 15, FontWeight weight = FontWeight.Normal)
    {
        var text = new SelectableTextBlock { Text = value, TextWrapping = TextWrapping.Wrap, FontSize = size, FontWeight = weight };
        text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(role));
        return text;
    }
}
