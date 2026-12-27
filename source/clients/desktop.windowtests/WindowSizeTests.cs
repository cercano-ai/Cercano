using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class WindowSizeTests
{
    private static string TempDir() =>
        Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"))).FullName;

    private static void Resize(Window window, double width, double height)
    {
        window.Width = width;
        window.Height = height;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    [AvaloniaFact]
    public void ResizedWindowRestoresSizeAfterClose()
    {
        var dir = TempDir();
        try
        {
            var path = Path.Combine(dir, "window.json");
            var first = new MainWindow { DataContext = new WorkspaceViewModel() };
            first.LoadWindowSize(path);
            first.Show();
            Resize(first, 1111, 777);
            Assert.Equal((1111d, 777d), (first.ClientSize.Width, first.ClientSize.Height));
            // Maximized/minimized sizes must not replace the remembered normal size.
            first.WindowState = WindowState.Maximized;
            Resize(first, 1500, 900);
            first.WindowState = WindowState.Minimized;
            Resize(first, 900, 700);
            first.Close();

            var second = new MainWindow { DataContext = new WorkspaceViewModel() };
            try
            {
                second.LoadWindowSize(path);
                Assert.Equal((1111d, 777d), (second.Width, second.Height));
                second.Show();
                Assert.Equal((1111d, 777d), (second.ClientSize.Width, second.ClientSize.Height));
            }
            finally { second.Close(); }
        }
        finally { Directory.Delete(dir, true); }
    }

    [AvaloniaTheory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("""{"Width":-5,"Height":"NaN"}""")]
    [InlineData("""{"Width":0,"Height":0}""")]
    public void AbsentOrInvalidSettingsKeepDefaults(string? content)
    {
        var dir = TempDir();
        try
        {
            var path = Path.Combine(dir, "window.json");
            if (content != null) File.WriteAllText(path, content);
            var window = new MainWindow { DataContext = new WorkspaceViewModel() };
            window.LoadWindowSize(path);
            Assert.Equal((1440d, 860d), (window.Width, window.Height));
        }
        finally { Directory.Delete(dir, true); }
    }

    [AvaloniaFact]
    public void WindowsWithoutStorageDoNotWriteSettings()
    {
        var dir = TempDir();
        try
        {
            var window = new MainWindow { DataContext = new WorkspaceViewModel() };
            window.Show();
            window.Width = 1000;
            window.Close();
            Assert.Empty(Directory.EnumerateFileSystemEntries(dir));
            Assert.Equal(1440d, new MainWindow().Width);
        }
        finally { Directory.Delete(dir, true); }
    }
}
