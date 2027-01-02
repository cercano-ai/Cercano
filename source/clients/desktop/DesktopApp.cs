using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace Cercano.Desktop;

public sealed class DesktopApp : Application
{
    [STAThread]
    public static void Main(string[] args)
    {
        CrashReport.Install();
#if CERCANO_CHROMIUM_BETA
        // Main thread becomes the Avalonia UI thread; opt-in is handled inside.
        ChromiumBeta.Prepare();
#endif
        BuildAvaloniaApp().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }

    internal static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<DesktopApp>();
        // Set the default face, not individual controls, so explicit families and glyph fallback still apply.
        if (OperatingSystem.IsMacOS())
            builder.With(new FontManagerOptions { DefaultFamilyName = "Menlo" });
        return builder;
    }

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Styles.Add(new ActionButtonStyles());
        // Dialogs use the same page and text colors as the main window.
        Styles.Add(new Style(x => x.OfType<Window>())
        {
            Setters =
            {
                new Setter(Window.BackgroundProperty, new DynamicResourceExtension("Deep")),
                new Setter(Window.ForegroundProperty, new DynamicResourceExtension("Body")),
            }
        });
        Resources.ThemeDictionaries[ThemeVariant.Dark] = Palette.Dark;
        Resources.ThemeDictionaries[ThemeVariant.Light] = Palette.Daylight;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            RequestedThemeVariant = desktop.Args?.Contains("--daylight") == true
                ? ThemeVariant.Light : ThemeVariant.Dark;
#if CERCANO_CHROMIUM_BETA
            // Explicit local browser check: synthetic read-only chat, never an agent.
            var browserCheck = ChromiumCheckSession.Requested(desktop.Args ?? []);
            var model = browserCheck ? new WorkspaceViewModel() : new WorkspaceViewModel { Diagnostics = new(CrashReport.LogRoot) };
            ChromiumBeta.Connect(model);
            if (browserCheck)
            {
                var checkWindow = new MainWindow { DataContext = model };
                var checkLifetime = new CancellationTokenSource();
                var checkToken = checkLifetime.Token;
                checkWindow.Closed += (_, _) =>
                {
                    try { checkLifetime.Cancel(); }
                    finally
                    {
                        checkLifetime.Dispose();
                        try { ChromiumBeta.Shutdown(); }
                        finally { desktop.Shutdown(); }
                    }
                };
                checkWindow.Opened += async (_, _) =>
                {
                    try { await ChromiumCheckSession.StartAsync(model, desktop.Args ?? [], checkToken); }
                    catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or ArgumentException)
                    { if (!checkToken.IsCancellationRequested) model.ReportStatus(ChromiumCheckSession.Unavailable); }
                };
                desktop.MainWindow = checkWindow;
                base.OnFrameworkInitializationCompleted();
                return;
            }
#else
            var model = new WorkspaceViewModel { Diagnostics = new(CrashReport.LogRoot) };
#endif
            var window = new MainWindow { DataContext = model };
            model.Alerts = MacAlerts.For(window);
            window.LoadAppearance(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Cercano", "appearance.json"), desktop.Args?.Contains("--daylight") == true);
            window.LoadWindowSize(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Cercano", "window.json"));
            window.LoadAppZoom(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Cercano", "zoom.json"));
            window.LoadRecapFolds(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Cercano", "recap.json"));
            model.LoadSidebarSectionFolds(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Cercano", "sidebar-sections.json"));
            window.ApplyUpdatePlacement();
            var lifetime = new CancellationTokenSource();
            var token = lifetime.Token;
            AgentSession? session = null;
            bool releasing = false, released = false;
            window.Closing += async (_, e) =>
            {
                if (released || session?.IsPinned != true || e.Cancel) return;
                e.Cancel = true;
                if (releasing || model.ChangingChat) return;
                releasing = true;
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    var owners = model.RetainedSessions.OfType<AgentSession>().Append(session).ToArray();
                    await Task.WhenAll(owners.Select(owner => owner.ReleaseAsync(timeout.Token)));
                }
                catch (Exception ex) when (ex is Grpc.Core.RpcException or OperationCanceledException or InvalidOperationException or IOException)
                {
                    Console.Error.WriteLine("Could not confirm development session release.");
                }
                released = true;
                Avalonia.Threading.Dispatcher.UIThread.Post(window.Close);
            };
            window.Closed += (_, _) =>
            {
                try { lifetime.Cancel(); }
                finally { model.DisposeRetainedSessions(); session?.Dispose(); }
                lifetime.Dispose();
#if CERCANO_CHROMIUM_BETA
                // MainWindow's own Closed handler (subscribed in its constructor,
                // so it runs first) has already called model.ShutdownBrowsers().
                try { ChromiumBeta.Shutdown(); }
                finally
                {
#endif
                // Exit with the main window. Without an explicit shutdown the
                // process can linger and keep the development terminal
                // attached, forcing takeover prompts on the next launch.
                desktop.Shutdown();
#if CERCANO_CHROMIUM_BETA
                }
#endif
            };
            window.Opened += async (_, _) =>
            {
                try
                {
                    async Task<bool> Takeover(string conversation) => !token.IsCancellationRequested && !releasing &&
                        await new TakeoverDialog(conversation).ShowDialog<bool>(window) && !releasing && !token.IsCancellationRequested;
                    var target = ParseTarget(desktop.Args ?? []);
                    var restartChat = await UpdateLaunch.WaitForPreviousAsync(token);
                    if (restartChat != null && (target.Host == null || target.Observe)) throw new InvalidDataException();
                    var connected = target.Latest
                        ? await AgentSession.AttachLatestAsync(token, takeover: Takeover)
                        : target.Host != null
                        ? await AgentSession.AttachPinnedAsync(target.Host, token, target.Observe, takeover: Takeover)
                        : target.Address != null
                            ? await AgentSession.AttachAsync(target.Address, token)
                            : await LocalAgent.ConnectAsync(token, Takeover);
                    if (token.IsCancellationRequested) { connected.Dispose(); return; }
                    session = connected;
                    if (target.Observe) await model.WatchAsync(connected, token);
                    else
                    {
                        if (connected.IsPinned)
                        {
                            if (OperatingSystem.IsMacOS() && UpdateLaunch.Project(AppContext.BaseDirectory) is { } project)
                            {
                                model.UpdateLog = new(CrashReport.LogRoot);
                                model.StartDesktopUpdate = async (chat, cancellation) =>
                                {
                                    var owner = session!;
                                    bool Current() => !releasing && session == owner && !owner.ControlLost.IsCompleted &&
                                        owner.PinnedConversation == chat && model.CanFinishDesktopUpdate;
                                    if (!Current()) throw new UpdateFailure(UpdateStep.Preflight, UpdateFailure.ChatChanged);
                                    await UpdateLaunch.StartAsync(project, owner.DesktopStore, chat,
                                        desktop.Args?.Contains("--daylight") == true, Current, cancellation, model.ReportUpdateStage,
                                        HandoffFor(window), model.CaptureUpdateDrafts, model.Selected?.Id);
                                    Avalonia.Threading.Dispatcher.UIThread.Post(window.Close);
                                };
                            }
                            model.AcquireChat = async cancellation => releasing
                                ? throw new InvalidOperationException() : await session!.AcquireFreshAsync(cancellation);
                            model.ResumeOwner = async (id, cancellation) =>
                            {
                                if (releasing) throw new InvalidOperationException();
                                var origin = session!;
                                return await origin.ReopenAsync(id, warning =>
                                    Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
                                        !releasing && !cancellation.IsCancellationRequested && session == origin &&
                                        model.Selected?.Id == id && warning.Conversation == id &&
                                        await new RecoveryDialog(warning).ShowDialog<bool>(window) &&
                                        model.Selected?.Id == id && session == origin && !releasing && !cancellation.IsCancellationRequested), cancellation, conversation =>
                                    Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
                                        session == origin && conversation == id && model.Selected?.Id == id &&
                                        !cancellation.IsCancellationRequested && await Takeover(id) && session == origin &&
                                        model.Selected?.Id == id && !cancellation.IsCancellationRequested));
                            };
                            model.AdoptChat = replacement => session = (AgentSession)replacement;
                        }
                        await model.ConfigureNavigationAsync(connected.NavigationIdentity);
                        if (!token.IsCancellationRequested) await model.LoadAsync(session, connected.Address, token);
                        string? viewedChat = null;
                        var draftRestoreFailed = false;
                        if (!token.IsCancellationRequested && !connected.ControlLost.IsCompleted && target.Host is { } selection &&
                            connected.DesktopDraftTarget is { } draftTarget)
                        {
                            try
                            {
                                var restored = UpdateDraftHandoff.Restore(selection, draftTarget, restartChat, model.ImportUpdateDrafts);
                                restartChat ??= restored?.Owner;
                                viewedChat = restored?.Viewed;
                            }
                            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                                System.Text.Json.JsonException or NotSupportedException)
                            {
                                draftRestoreFailed = true;
                                model.ReportDraftRestoreFailure();
                            }
                        }
                        // Keep the handoff session available for recovery if draft import failed.
                        if (!draftRestoreFailed && restartChat != null && !token.IsCancellationRequested)
                        {
                            await model.RestoreUpdatedWorkspaceAsync(restartChat, viewedChat);
                            // The launcher's temporary owner is deliberately closed only after
                            // the replacement has been adopted. It is not a reusable chat.
                            if (model.ForgetRetainedOwner(connected))
                            {
                                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                                try { await connected.ReleaseAsync(deadline.Token); }
                                catch (Exception error) when (error is Grpc.Core.RpcException or IOException or
                                    InvalidOperationException or OperationCanceledException)
                                { Console.Error.WriteLine("Could not confirm temporary session release."); }
                                finally { connected.Dispose(); }
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
                    Grpc.Core.RpcException or IOException or InvalidDataException or NotSupportedException or EntryPointNotFoundException or UnauthorizedAccessException or System.Text.Json.JsonException or FormatException or System.ComponentModel.Win32Exception or OperationCanceledException)
                {
                    if (!token.IsCancellationRequested) model.ConnectionFailed(ex);
                }
            };
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }

    // AppKit and Avalonia window state are read on the UI thread only.
    internal static UpdateHandoff HandoffFor(MainWindow window) => new(
        () => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => MacWindowSpace.Presence(window)).GetTask(),
        () => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(window.Activate).GetTask(),
        () => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => window.CurrentPlacement()?.Format()).GetTask());

    public static (string? Address, string? Host, bool Observe, bool Latest) ParseTarget(string[] args)
    {
        string? address = null, host = null;
        bool observe = false, developmentHost = false, latest = false;
        for (int i = 0; i < args.Length; ++i)
        {
            if (args[i].StartsWith("--observe", StringComparison.Ordinal))
            {
                if (observe || args[i] != "--observe") throw new ArgumentException();
                observe = true;
                continue;
            }
            var parts = args[i].Split('=', 2);
            if (parts[0] is not ("--address" or "--dev-host" or "--session"))
            {
                if (parts[0].StartsWith("--", StringComparison.Ordinal) && parts[0] != "--daylight") throw new ArgumentException();
                continue;
            }
            if (address != null || host != null || latest) throw new ArgumentException();
            // Peek first: a flag after bare --dev-host must be parsed on the next iteration.
            var value = parts.Length == 2 ? parts[1] : i + 1 < args.Length ? args[i + 1] : null;
            // Bare --dev-host attaches to the latest published target, like the
            // terminal's installed flow; the other selectors need a value.
            if (value == null || value.StartsWith("--", StringComparison.Ordinal))
            {
                if (parts.Length == 1 && parts[0] == "--dev-host")
                {
                    latest = true;
                    developmentHost = true;
                    continue;
                }
                throw new ArgumentException();
            }
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException();
            if (parts.Length == 1) ++i;
            if (parts[0] == "--address") address = value;
            else { host = value; developmentHost = parts[0] == "--dev-host"; }
        }
        if (observe && host == null) throw new ArgumentException();
        if (!developmentHost && Environment.GetEnvironmentVariable("CERCANO_LAUNCHED_DEVELOPMENT") == "1")
            throw new InvalidOperationException("A pinned development host is required.");
        return (address, host, observe, latest);
    }
}
