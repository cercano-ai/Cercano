using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Styling;

namespace Cercano.Desktop;

/// <summary>
/// Shared presentation for settings pages, matching desktop.study/Settings.cs.
/// Colors are palette resource keys, so open pages follow theme changes.
/// </summary>
internal static class SettingsUi
{
    private static readonly FontFamily Mono = new("Menlo, Consolas, monospace");
    // The study's body copy uses the system sans. macOS defaults the app to Menlo, so name the
    // system face (as main chat prose does); other platforms already inherit their system sans.
    internal static readonly FontFamily? Body = OperatingSystem.IsMacOS() ? new(".SF NS") : null;

    /// <summary>
    /// Centers a page in the 1020-wide column, including its gutters. SettingsShell applies this to
    /// every page; the page stays the direct ScrollViewer content because slash commands look it up there.
    /// Body copy inherits the sans face; titles, headings, labels, buttons and fields stay monospace.
    /// </summary>
    internal static void PlaceInColumn(Control page)
    {
        page.Margin = new(40, 32, 40, 48);
        page.MaxWidth = 1020 - 80;
        UseBodyFont(page);
    }

    /// <summary>Body copy inherits the sans face; fields keep the monospace one.</summary>
    internal static void UseBodyFont(Control page)
    {
        if (Body == null) return;
        page.SetValue(TextElement.FontFamilyProperty, Body);
        // Field values are model names, addresses, keys and colors; the composer sample previews the Menlo composer.
        foreach (var selector in new Func<Selector?, Selector>[] { x => x.OfType<TextBox>(), x => x.OfType<ComboBox>(),
            x => x.OfType<NumericUpDown>(), x => x.OfType<TextBlock>().Name("ComposerSample") })
            page.Styles.Add(new Style(selector) { Setters = { new Setter(TextElement.FontFamilyProperty, Mono) } });
    }

    /// <summary>Page title, description and sections with the standard spacing.</summary>
    internal static StackPanel Page(string title, string description, params Control[] sections)
    {
        var heading = Text(title, 29, "Strong");
        heading.FontWeight = FontWeight.SemiBold;
        heading.FontFamily = Mono; // Page titles stay Menlo; only body copy is sans.
        AutomationProperties.SetHeadingLevel(heading, 1);
        var page = Stack(26, Stack(6, heading, Text(description, 15)));
        page.Children.AddRange(sections);
        return page;
    }

    internal static TextBlock Text(string text, double size = 14, string ink = "Muted") =>
        Ink(new TextBlock { Text = text, FontSize = size }, ink);

    /// <summary>Applies body-copy layout and a palette color to an existing text block.</summary>
    internal static T Ink<T>(T text, string ink = "Muted") where T : TextBlock
    {
        text.TextWrapping = TextWrapping.Wrap;
        text.VerticalAlignment = VerticalAlignment.Center;
        text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(ink));
        return text;
    }

    internal static TextBlock Label(string text, string ink = "Muted", double size = 13)
    {
        var label = Text(text, size, ink);
        label.FontFamily = Mono;
        return label;
    }

    /// <summary>Gold monospace section heading.</summary>
    internal static TextBlock Heading(string text)
    {
        var heading = Label(text, "Gold", 14);
        AutomationProperties.SetHeadingLevel(heading, 2);
        return heading;
    }

    internal static Border Card(Control child, double padding = 18) =>
        Fill(new Border { Child = child, CornerRadius = new(7), Padding = new(padding) }, "Surface");

    /// <summary>A section heading above one card, with a divider between rows. A hidden row hides its divider and padding.</summary>
    internal static StackPanel Group(string title, params Control[] rows)
    {
        var body = Stack(0);
        foreach (var row in rows)
        {
            if (body.Children.Count != 0)
            {
                var line = Fill(new Border { Height = 1 }, "Line");
                line.Bind(Visual.IsVisibleProperty, row.GetObservable(Visual.IsVisibleProperty));
                body.Children.Add(line);
            }
            var wrapper = new Border { Child = row, Padding = new(18, 12) };
            wrapper.Bind(Visual.IsVisibleProperty, row.GetObservable(Visual.IsVisibleProperty));
            body.Children.Add(wrapper);
        }
        return Stack(10, Heading(title), Card(body, 0));
    }

    /// <summary>Setting name and detail on the left, its field on the right.</summary>
    internal static Grid Row(string name, string detail, Control field)
    {
        var text = Stack(4, Text(name, 16, "Strong"));
        if (detail.Length != 0) text.Children.Add(Text(detail));
        text.VerticalAlignment = VerticalAlignment.Center;
        text.Margin = new(0, 0, 18, 0);
        field.VerticalAlignment = VerticalAlignment.Center;
        // Buttons are named by their action; the row name labels input fields.
        if (field is ComboBox or TextBox or ToggleSwitch or NumericUpDown or Slider)
        {
            AutomationProperties.SetName(field, name);
            if (detail.Length != 0) AutomationProperties.SetHelpText(field, detail);
        }
        return Columns("*,Auto", text, field);
    }

    internal static ComboBox Choice(ComboBox box, double width = 220)
    {
        box.Width = width;
        box.FontSize = 14;
        box.CornerRadius = new(4);
        box.Padding = new(12, 7);
        box.VerticalAlignment = VerticalAlignment.Center;
        box.Bind(ComboBox.BackgroundProperty, new DynamicResourceExtension("Deep"));
        box.Bind(ComboBox.ForegroundProperty, new DynamicResourceExtension("Body"));
        box.Bind(ComboBox.BorderBrushProperty, new DynamicResourceExtension("Line"));
        return box;
    }

    /// <summary>Text field matching <see cref="Choice"/>.</summary>
    internal static TextBox Field(TextBox box, double width = 220)
    {
        box.Width = width;
        box.FontSize = 14;
        box.VerticalAlignment = VerticalAlignment.Center;
        box.Bind(TextBox.BackgroundProperty, new DynamicResourceExtension("Deep"));
        box.Bind(TextBox.ForegroundProperty, new DynamicResourceExtension("Body"));
        box.Bind(TextBox.BorderBrushProperty, new DynamicResourceExtension("Line"));
        return box;
    }

    /// <summary>Settings-sized monospace button in a shared action style. Use Primary for a section's main action.</summary>
    internal static Button ActionButton(Button button, ActionKind kind = ActionKind.Secondary)
    {
        button.FontFamily = Mono;
        button.FontSize = 13;
        button.Padding = new(10, 7);
        button.VerticalAlignment = VerticalAlignment.Center;
        return button.As(kind);
    }

    internal static StackPanel Stack(double spacing, params Control[] children)
    {
        var stack = new StackPanel { Spacing = spacing };
        stack.Children.AddRange(children);
        return stack;
    }

    internal static StackPanel Inline(double spacing, params Control[] children)
    {
        var stack = Stack(spacing, children);
        stack.Orientation = Orientation.Horizontal;
        return stack;
    }

    /// <summary>Horizontal actions that wrap instead of clipping in a narrow window.</summary>
    internal static WrapPanel Flow(params Control[] children)
    {
        var flow = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        flow.Children.AddRange(children);
        return flow;
    }

    internal static Grid Columns(string columns, params Control[] children)
    {
        var row = new Grid { ColumnDefinitions = new(columns) };
        for (var i = 0; i < children.Length; i++) { Grid.SetColumn(children[i], i); row.Children.Add(children[i]); }
        return row;
    }

    internal static Border Fill(Border border, string ink)
    {
        border.Bind(Border.BackgroundProperty, new DynamicResourceExtension(ink));
        return border;
    }
}
