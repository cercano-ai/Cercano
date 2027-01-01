using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.VisualTree;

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
            if (section.Label is "Spec path" or "Plan path") AddDocumentLink(group, section);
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
            var label = $"Additional details ({prompt.AdditionalArgumentCount})";
            var toggle = new ToggleButton
            {
                Content = "▸ " + label, HorizontalAlignment = HorizontalAlignment.Left,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(6, 2)
            };
            toggle.Bind(ToggleButton.ForegroundProperty, new DynamicResourceExtension("Lime"));
            AutomationProperties.SetName(toggle, "Additional details");
            AutomationProperties.SetHelpText(toggle, prompt.AdditionalArgumentCountText);
            var details = Text(extra, "Body");
            details.IsVisible = false;
            toggle.IsCheckedChanged += (_, _) =>
            {
                details.IsVisible = toggle.IsChecked == true;
                toggle.Content = (details.IsVisible ? "▾ " : "▸ ") + label;
            };
            content.Children.Add(toggle);
            content.Children.Add(details);
        }
    }

    // Opens the plan/spec in the embedded preview only; never answers or dismisses the review.
    private void AddDocumentLink(StackPanel group, ApprovalSection section)
    {
        var kind = section.Label == "Spec path" ? "spec" : "plan";
        var title = kind == "spec" ? "Spec" : "Plan";
        if (ApprovalReviewLinks.PreviewPath(section.Text) is not { } path)
        {
            group.Children.Add(Text("Preview unavailable for this path.", "Muted", 13));
            return;
        }
        var link = new Button
        {
            Content = "Open preview", HorizontalAlignment = HorizontalAlignment.Left,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(6, 2),
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)
        };
        link.Bind(Button.ForegroundProperty, new DynamicResourceExtension("Lime"));
        AutomationProperties.SetName(link, $"Open {kind} preview");
        AutomationProperties.SetHelpText(link, $"Shows {path} in the preview pane without answering this request.");
        ToolTip.SetTip(link, $"Preview {path}");
        var status = Text("", "Muted", 13);
        status.IsVisible = false;
        link.Click += async (_, _) =>
        {
            status.IsVisible = false;
            if (!this.IsAttachedToVisualTree() || TopLevel.GetTopLevel(this) is not { DataContext: WorkspaceViewModel vm })
                return;
            var outcome = await vm.OpenApprovalDocumentAsync(Prompt, path);
            if (outcome != ApprovalLinkOutcome.Unavailable || !this.IsAttachedToVisualTree()) return;
            status.Text = $"{title} preview unavailable. The file may be missing, outside the workspace, or unsupported.";
            status.IsVisible = true;
        };
        group.Children.Add(link);
        group.Children.Add(status);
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
