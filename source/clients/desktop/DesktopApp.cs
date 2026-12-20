using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace Cercano.Desktop;

public sealed class DesktopApp : Application
{
    [STAThread]
    public static void Main(string[] args) => AppBuilder.Configure<DesktopApp>()
        .UsePlatformDetect().StartWithClassicDesktopLifetime(args);

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Resources.ThemeDictionaries[ThemeVariant.Dark] = Palette.Dark;
        Resources.ThemeDictionaries[ThemeVariant.Light] = Palette.Daylight;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            RequestedThemeVariant = desktop.Args?.Contains("--daylight") == true
                ? ThemeVariant.Light : ThemeVariant.Dark;
            desktop.MainWindow = new MainWindow { DataContext = new WorkspaceViewModel() };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
