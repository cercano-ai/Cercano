using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

partial class Workspace
{
    readonly Border recap = new();
    readonly Dictionary<int, string> summaries = new()
    {
        [0] = "Checked the TUI palette and shortcuts. Screenshot export is blocked.",
        [1] = "Reviewed how to restore images when a conversation resumes.",
        [2] = "Reserved Enter for new lines and Cmd/Ctrl+Enter for sending."
    };

    void ShowRecap()
    {
        recap.IsVisible = summaries.TryGetValue(chat, out var summary);
        recap.Child = null;
        if (!recap.IsVisible) return;
        var label = Label("recap", Lime, 14);
        label.VerticalAlignment = VerticalAlignment.Top;
        label.Margin = new(0, 2, 12, 0);
        var text = new SelectableTextBlock
        {
            Text = summary, FontSize = 15, FontStyle = FontStyle.Italic,
            Foreground = Ink(Gold), TextWrapping = TextWrapping.Wrap, LineHeight = 21
        };
        recap.Padding = new(22, 10, 22, 4);
        recap.Child = Layout("Auto,*", true, label, text);
    }

    enum Severity { Info, Warning, Error }

    static Control Message(Severity severity, string title, string detail)
    {
        var (symbol, color) = severity switch
        {
            Severity.Warning => ("⚠", "Warning"),
            Severity.Error => ("⚠", "Error"),
            _ => ("ⓘ", Cyan)
        };
        var heading = Label($"{symbol}  {title}", color, 14);
        heading.FontWeight = FontWeight.SemiBold;
        var text = new SelectableTextBlock
        {
            Text = detail, TextWrapping = TextWrapping.Wrap, FontSize = 15, LineHeight = 21,
            Foreground = Ink(severity == Severity.Info ? Muted : "Body")
        };
        return new Border
        {
            BorderBrush = Ink(color), BorderThickness = new(3, 0, 0, 0),
            Padding = new(13, 2, 0, 2), Child = Stack(false, 4, heading, text)
        };
    }
}
