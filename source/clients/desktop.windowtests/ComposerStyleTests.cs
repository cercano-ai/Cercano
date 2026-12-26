using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class ComposerStyleTests
{
    // The focused composer must stay a flat study surface: no Fluent accent
    // (blue) border or background may leak in from the TextBox focus state.
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void FocusedComposerKeepsSingleSurface(bool daylight)
    {
        var window = new MainWindow { DataContext = new WorkspaceViewModel() };
        var path = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid() + "N.json");
        window.LoadAppearance(path, daylight, customThemes: new CustomThemes(path + ".themes"));
        window.Show();
        try
        {
            var editor = window.FindControl<ChatEditor>("Composer")!;
            var box = Assert.IsAssignableFrom<TextBox>(editor.Child);
            Assert.True(box.Focus());
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(box.IsFocused);
            var border = box.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_BorderElement");
            Assert.Equal(new Thickness(0), border.BorderThickness);
            Assert.Equal(0, Assert.IsAssignableFrom<ISolidColorBrush>(border.Background).Color.A);
            Assert.Equal(window.Resources["Surface"], box.Background);
            Assert.Equal(16, box.FontSize);
        }
        finally { window.Close(); }
    }
}
