using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Cercano.Desktop;

internal sealed class ApprovalReviewView : Border
{
    internal ToolPrompt Prompt { get; }

    internal ApprovalReviewView(ToolPrompt prompt)
    {
        Prompt = prompt;
        var review = prompt.Review!;
        Margin = new Thickness(20, 8);
        Padding = new Thickness(16, 12);
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(6);
        this.Bind(BorderBrushProperty, new DynamicResourceExtension("Line"));
        var content = new StackPanel { Spacing = 10 };
        Child = content;
        content.Children.Add(Text(prompt.Heading, "Gold", 18, FontWeight.SemiBold));
        foreach (var section in review.Sections)
        {
            var group = new StackPanel { Spacing = 3 };
            group.Children.Add(Text(section.Label, "Chat", 13, FontWeight.SemiBold));
            if (section.Text != null) group.Children.Add(Text(section.Text, "Body"));
            if (section.Bullets != null)
                foreach (var bullet in section.Bullets)
                {
                    var item = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                    item.Children.Add(Text("•", "Muted"));
                    var body = Text(bullet, "Body");
                    body.Margin = new Thickness(8, 0, 0, 0);
                    Grid.SetColumn(body, 1);
                    item.Children.Add(body);
                    group.Children.Add(item);
                }
            content.Children.Add(group);
        }
        content.Children.Add(Text(review.Consequences, "Muted"));
        if (prompt.AdditionalArguments is { } extra)
        {
            var toggle = new ToggleButton
            {
                Content = "▸ Additional details", HorizontalAlignment = HorizontalAlignment.Left,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(6, 2)
            };
            toggle.Bind(ToggleButton.ForegroundProperty, new DynamicResourceExtension("Lime"));
            AutomationProperties.SetName(toggle, "Additional details");
            var details = Text(extra, "Body");
            details.IsVisible = false;
            toggle.IsCheckedChanged += (_, _) =>
            {
                details.IsVisible = toggle.IsChecked == true;
                toggle.Content = details.IsVisible ? "▾ Additional details" : "▸ Additional details";
            };
            content.Children.Add(toggle);
            content.Children.Add(details);
        }
    }

    private static SelectableTextBlock Text(string value, string role, double size = 15, FontWeight weight = FontWeight.Normal)
    {
        var text = new SelectableTextBlock
        {
            Text = value, TextWrapping = TextWrapping.Wrap, FontSize = size, FontWeight = weight,
            FontFamily = new FontFamily("Arial, DejaVu Sans")
        };
        text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(role));
        return text;
    }
}
