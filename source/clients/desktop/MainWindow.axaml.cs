using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Cercano.Desktop;

public sealed class HistoryView : ScrollViewer
{
    public HistoryView()
    {
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
        DataContextChanged += (_, _) => Content = DataContext is TranscriptRows rows ? new TranscriptControl(rows) : null;
    }
}

public partial class MainWindow : Window
{
    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
