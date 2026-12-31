using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

/// Saved app zoom and owner zoom in dialogs. Settings live in per-test temp folders, never the user's.
public sealed class AppZoomPersistenceTests
{
    private static RawInputModifiers Primary => OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

    [AvaloniaFact]
    public void ZoomSurvivesRestartAndResetIsRemembered() => WithFolder(path =>
    {
        var first = Open(path);
        try { Zoom(first, 3); }
        finally { first.Close(); }
        Assert.Equal(130, Saved(path));

        var second = Open(path);
        try
        {
            Assert.Equal(1.3, Scale(second), 6);
            Press(second, PhysicalKey.Digit0, Primary);
            Assert.Equal(1, Scale(second), 6);
        }
        finally { second.Close(); }
        Assert.Equal(100, Saved(path));

        var third = Open(path);
        try { Assert.Equal(1, Scale(third), 6); }
        finally { third.Close(); }
    });

    [AvaloniaTheory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("""{"Percent":"big"}""")]
    [InlineData("""{"Percent":0}""")]
    [InlineData("""{"Percent":40}""")]
    [InlineData("""{"Percent":210}""")]
    [InlineData("""{"Percent":125}""")]
    [InlineData("""{"Percent":-100}""")]
    [InlineData("null")]
    public void MissingOrInvalidSettingsStartAtOneHundredPercent(string? content) => WithFolder(path =>
    {
        if (content != null) File.WriteAllText(path, content);
        var window = Open(path);
        try
        {
            Assert.Equal(1, Scale(window), 6);
            // Loading never rewrites the file; only a zoom change does.
            Assert.Equal(content, File.Exists(path) ? File.ReadAllText(path) : null);
            Zoom(window, 1);
            Assert.Equal(1.1, Scale(window), 6);
        }
        finally { window.Close(); }
        Assert.Equal(110, Saved(path));
    });

    [AvaloniaFact]
    public void OversizedSettingsAreIgnored() => WithFolder(path =>
    {
        File.WriteAllText(path, """{"Percent":150}""" + new string(' ', 5000));
        var window = Open(path);
        try { Assert.Equal(1, Scale(window), 6); }
        finally { window.Close(); }
    });

    [AvaloniaTheory]
    [InlineData(50)]
    [InlineData(200)]
    public void BoundsAreRestoredExactly(int percent) => WithFolder(path =>
    {
        File.WriteAllText(path, $$"""{"Percent":{{percent}}}""");
        var window = Open(path);
        try
        {
            Assert.Equal(percent / 100d, Scale(window), 6);
            // Already at a bound: one more step in that direction changes nothing.
            Zoom(window, percent == 200 ? 1 : -1);
            Assert.Equal(percent / 100d, Scale(window), 6);
        }
        finally { window.Close(); }
    });

    [AvaloniaFact]
    public void WindowsWithoutStorageNeitherReadNorWrite()
    {
        var window = new MainWindow { DataContext = new WorkspaceViewModel() };
        window.Show();
        try
        {
            Zoom(window, 2);
            Assert.Equal(1.2, Scale(window), 6);
        }
        finally { window.Close(); }
        var fresh = new MainWindow { DataContext = new WorkspaceViewModel() };
        fresh.Show();
        try { Assert.Equal(1, Scale(fresh), 6); }
        finally { fresh.Close(); }
    }

    [AvaloniaFact]
    public void RestoredZoomKeepsPreviewScaleAndLayout() => WithFolder(path =>
    {
        File.WriteAllText(path, """{"Percent":150}""");
        var window = Open(path);
        try
        {
            var preview = window.FindControl<ImageSurface>("PreviewSurface")!;
            Assert.Equal(1.5, Scale(window), 6);
            // 1440 at 150% lays out as 960, the same narrow layout zooming by hand gives.
            Assert.False(window.FindControl<Control>("ProjectsPane")!.IsVisible);
            var before = (preview.View.Fit, preview.View.Scale);
            Zoom(window, -5);
            Assert.Equal(before, (preview.View.Fit, preview.View.Scale));
            Assert.True(window.FindControl<Control>("ProjectsPane")!.IsVisible);
            AssertHit(window, window.FindControl<Control>("HelpButton")!);
        }
        finally { window.Close(); }
    });

    public static TheoryData<string, int> Dialogs()
    {
        var data = new TheoryData<string, int>();
        foreach (var dialog in new[] { "rename", "stop", "takeover", "recovery" })
            foreach (var percent in new[] { 100, 150, 200 })
                data.Add(dialog, percent);
        return data;
    }

    [AvaloniaTheory]
    [MemberData(nameof(Dialogs))]
    public void DialogsDrawAtTheOwnerZoomWithFocusAndHitTests(string kind, int percent) => WithFolder(path =>
    {
        if (percent != 100) File.WriteAllText(path, $$"""{"Percent":{{percent}}}""");
        var owner = Open(path);
        try
        {
            Palette.Apply(owner, "synthwave");
            var (dialog, focused, buttons) = OpenDialog(owner, kind);
            var scale = percent / 100d;
            var content = Body(dialog);
            Assert.Equal(scale, content.TransformToVisual(dialog)!.Value.M11, 6);
            // Exactly one scale between the dialog and its controls: no double scaling.
            foreach (var label in buttons)
            {
                var button = Find<Button>(dialog, label);
                Assert.Equal(scale, button.TransformToVisual(dialog)!.Value.M11, 6);
                Assert.True(new Rect(dialog.ClientSize).Inflate(1).Contains(On(dialog, button)),
                    $"{kind}@{percent} {label} {On(dialog, button)} outside {dialog.ClientSize}");
                if (button.IsEnabled) AssertHit(dialog, button);
            }
            Assert.True(focused(dialog).IsFocused, $"{kind}@{percent}: focus");
            DialogThemeTests.AssertPalette(owner, dialog, "synthwave");
            Capture(dialog, $"{kind}-{percent}");
        }
        finally
        {
            foreach (var owned in owner.OwnedWindows.ToArray()) owned.Close();
            owner.Close();
        }
    });

    // At 100% there is nothing to rescale, but owned dialogs must still be recentered on the owner's frame once
    // open, as at other zooms. Headless has no title bar, so a handler that runs first moves the dialog away and
    // the test checks the dialog-zoom recentering brings it back.
    [AvaloniaFact]
    public void DialogsAreRecenteredOnTheOwnerAtOneHundredPercent() => WithFolder(path =>
    {
        var owner = Open(path);
        var dialog = new TakeoverDialog("chat-id");
        var away = new PixelPoint(3, 5);
        dialog.Opened += (_, _) => dialog.Position = away;
        try
        {
            _ = dialog.ShowDialog<bool>(owner);
            Settle(dialog);
            var size = PixelSize.FromSize(dialog.FrameSize ?? dialog.ClientSize, dialog.DesktopScaling);
            var expected = new PixelRect(owner.Position, PixelSize.FromSize(owner.FrameSize ?? owner.ClientSize, owner.DesktopScaling))
                .CenterRect(new PixelRect(size)).Position;
            Assert.NotEqual(away, expected);
            Assert.Equal(expected, dialog.Position);
            Assert.True(Find<Button>(dialog, "Cancel").IsFocused, "takeover@100: focus");
        }
        finally
        {
            foreach (var owned in owner.OwnedWindows.ToArray()) owned.Close();
            owner.Close();
        }
    });

    [AvaloniaTheory]
    [InlineData("rename")]
    [InlineData("takeover")]
    public void ZoomChordsWhileADialogIsOpenRescaleItOnce(string kind) => WithFolder(path =>
    {
        var owner = Open(path);
        try
        {
            var (dialog, _, buttons) = OpenDialog(owner, kind);
            var width = dialog.ClientSize.Width;
            Invoke(owner, "SetZoom", 150);
            Settle(dialog);
            Assert.Equal(1.5, Body(dialog).TransformToVisual(dialog)!.Value.M11, 6);
            Assert.Equal(width * 1.5, dialog.ClientSize.Width, 1);
            Invoke(owner, "SetZoom", 100);
            Settle(dialog);
            Assert.Equal(1, Body(dialog).TransformToVisual(dialog)!.Value.M11, 6);
            Assert.Equal(width, dialog.ClientSize.Width, 1);
            AssertHit(dialog, Find<Button>(dialog, buttons[0]));
        }
        finally
        {
            foreach (var owned in owner.OwnedWindows.ToArray()) owned.Close();
            owner.Close();
        }
    });

    [AvaloniaFact]
    public void UnownedWindowsKeepTheirOwnScale() => WithFolder(path =>
    {
        File.WriteAllText(path, """{"Percent":170}""");
        var owner = Open(path);
        var standalone = new Window { Width = 300, Height = 200, Content = new Button { Content = "Plain" } };
        try
        {
            standalone.Show();
            Settle(standalone);
            var button = standalone.GetVisualDescendants().OfType<Button>().Single();
            Assert.Equal(1, button.TransformToVisual(standalone)!.Value.M11, 6);
            Assert.Equal(300, standalone.ClientSize.Width, 1);
        }
        finally { standalone.Close(); owner.Close(); }
    });

    private static (Window Dialog, Func<Window, Control> Focused, string[] Buttons) OpenDialog(MainWindow owner, string kind)
    {
        switch (kind)
        {
            case "rename":
                Invoke(owner, "RenameChatAsync", new ChatSummary("id", "Title", "", ""), owner.DataContext!);
                return (Shown(owner), d => d.GetVisualDescendants().OfType<TextBox>().Single(), ["Cancel", "Rename"]);
            case "stop":
                Invoke(owner, "ConfirmTaskStopAsync", new TaskStopTarget("parent", "task", "child", 1), CancellationToken.None);
                return (Shown(owner), d => Find<Button>(d, "Cancel"), ["Cancel", "Request stop"]);
            case "takeover":
                _ = new TakeoverDialog("chat-id").ShowDialog<bool>(owner);
                return (Shown(owner), d => Find<Button>(d, "Cancel"), ["Cancel", "Take over here"]);
            default:
                _ = new RecoveryDialog(new RecoveryWarning("chat-id", "old", "1", "op", "new")).ShowDialog<bool>(owner);
                return (Shown(owner), d => Find<Button>(d, "Cancel"), ["Cancel", "Terminate old host and recover"]);
        }
    }

    private static Window Shown(MainWindow owner)
    {
        var dialog = Assert.Single(owner.OwnedWindows);
        Settle(dialog);
        return dialog;
    }

    private static Control Body(Window dialog) =>
        ((LayoutTransformControl)dialog.Content!).Child!;

    private static T Find<T>(Window window, string label) where T : ContentControl =>
        window.GetVisualDescendants().OfType<T>().Single(c => Equals(c.Content, label));

    private static void Invoke(MainWindow owner, string method, params object[] args) =>
        typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(owner, args);

    private static void WithFolder(Action<string> test)
    {
        var dir = Directory.CreateTempSubdirectory("cercano-zoom-");
        try { test(Path.Combine(dir.FullName, "zoom.json")); }
        finally { dir.Delete(true); }
    }

    private static MainWindow Open(string path)
    {
        var window = new MainWindow { DataContext = new WorkspaceViewModel() };
        window.LoadAppZoom(path);
        window.Show();
        Settle(window);
        return window;
    }

    private static int? Saved(string path) =>
        File.Exists(path) ? System.Text.Json.JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("Percent").GetInt32() : null;

    private static double Scale(MainWindow window) =>
        window.FindControl<Control>("MainSurface")!.TransformToVisual(window)!.Value.M11;

    private static Rect On(Window window, Control control) =>
        new Rect(control.Bounds.Size).TransformToAABB(control.TransformToVisual(window)!.Value);

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        // Hit tests read the committed scene; the second tick commits transforms changed by the first.
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }

    private static void Press(MainWindow window, PhysicalKey key, RawInputModifiers modifiers)
    {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
        Settle(window);
    }

    private static void Zoom(MainWindow window, int steps)
    {
        for (var i = 0; i < Math.Abs(steps); i++) Press(window, steps > 0 ? PhysicalKey.Equal : PhysicalKey.Minus, Primary);
    }

    private static void AssertHit(Window window, Control control)
    {
        var bounds = On(window, control);
        var hit = window.InputHitTest(bounds.Center) as Visual;
        Assert.True(hit != null && (hit == control || control.IsVisualAncestorOf(hit)),
            $"{control} at {bounds}: hit {hit} {hit?.Bounds} in client {window.ClientSize}");
    }

    private static void Capture(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("CERCANO_ZOOM_CAPTURE") is not { Length: > 0 } folder) return;
        window.CaptureRenderedFrame()?.Save(Path.Combine(folder, name + ".png"));
    }
}
