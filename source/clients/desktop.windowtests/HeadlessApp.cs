using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Cercano.Desktop.WindowTests;

[assembly: AvaloniaTestApplication(typeof(HeadlessApp))]
[assembly: AvaloniaTestFramework]

namespace Cercano.Desktop.WindowTests;

public static class HeadlessApp
{
    // No desktop lifetime: use the production styles/resources without starting agent discovery.
    public static AppBuilder BuildAvaloniaApp() => DesktopApp.BuildAvaloniaApp()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
