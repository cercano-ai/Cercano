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
            var model = new WorkspaceViewModel();
            var window = new MainWindow { DataContext = model };
            var lifetime = new CancellationTokenSource();
            var token = lifetime.Token;
            IAgentSession? session = null;
            window.Closed += (_, _) =>
            {
                lifetime.Cancel();
                session?.Dispose();
                lifetime.Dispose();
            };
            window.Opened += async (_, _) =>
            {
                try
                {
                    var address = ExplicitAddress(desktop.Args ?? []) ?? await LocalAgent.DiscoverAsync(token);
                    var connected = await AgentSession.AttachAsync(address, token);
                    if (token.IsCancellationRequested) { connected.Dispose(); return; }
                    session = connected;
                    await model.LoadAsync(session, address, token);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
                    Grpc.Core.RpcException or IOException or System.ComponentModel.Win32Exception or OperationCanceledException)
                {
                    if (!token.IsCancellationRequested) model.ConnectionFailed(ex);
                }
            };
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }

    internal static string? ExplicitAddress(string[] args)
    {
        string? address = null;
        for (int i = 0; i < args.Length; ++i)
        {
            var arg = args[i];
            if (arg.StartsWith("--dev-host", StringComparison.Ordinal))
                throw new InvalidOperationException("Pinned connection required.");
            if (arg == "--address")
                address = ++i < args.Length ? args[i] : throw new ArgumentException();
            else if (arg.StartsWith("--address=", StringComparison.Ordinal))
                address = arg[10..];
        }
        return address;
    }
}
