using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

/// <summary>App-wide zoom, observed only through input, geometry and hit tests.</summary>
public sealed class AppZoomWindowTests
{
    private static RawInputModifiers Primary => OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
    private static RawInputModifiers Other => OperatingSystem.IsMacOS() ? RawInputModifiers.Control : RawInputModifiers.Meta;

    [AvaloniaTheory]
    [InlineData(PhysicalKey.Equal, false, 1.1)]
    [InlineData(PhysicalKey.Equal, true, 1.1)] // Cmd and the shifted "+" character
    [InlineData(PhysicalKey.NumPadAdd, false, 1.1)]
    [InlineData(PhysicalKey.Minus, false, .9)]
    [InlineData(PhysicalKey.NumPadSubtract, false, .9)]
    public void PrimaryChordsStepTenPercentAndZeroResets(PhysicalKey key, bool shift, double expected) => Run(window =>
    {
        Press(window, key, Primary | (shift ? RawInputModifiers.Shift : RawInputModifiers.None));
        Assert.Equal(expected, Scale(window), 6);
        Press(window, PhysicalKey.Digit0, Primary);
        Assert.Equal(1, Scale(window), 6);
    });

    [AvaloniaFact]
    public void OtherModifiersAndPlainKeysDoNotZoom() => Run(window =>
    {
        var editor = Editor(window);
        editor.Focus();
        foreach (var modifiers in new[] { RawInputModifiers.None, RawInputModifiers.Shift, Other, Primary | RawInputModifiers.Alt })
        {
            Press(window, PhysicalKey.Equal, modifiers);
            Press(window, PhysicalKey.NumPadAdd, modifiers);
        }
        Press(window, PhysicalKey.Minus, Primary | RawInputModifiers.Shift);
        Assert.Equal(1, Scale(window), 6);
    });

    [AvaloniaFact]
    public void StepsAreBoundedAndReturnExactly() => Run(window =>
    {
        for (var i = 0; i < 30; i++) Press(window, PhysicalKey.Equal, Primary);
        Assert.Equal(2, Scale(window), 6);
        for (var i = 0; i < 10; i++) Press(window, PhysicalKey.Minus, Primary);
        Assert.Equal(1, Scale(window), 6);
        for (var i = 0; i < 30; i++) Press(window, PhysicalKey.Minus, Primary);
        Assert.Equal(.5, Scale(window), 6);
    });

    [AvaloniaTheory]
    [InlineData(1440, 860, 5)]
    [InlineData(1440, 860, 10)]
    [InlineData(1440, 860, -5)]
    [InlineData(800, 650, 5)]
    [InlineData(800, 650, 10)]
    public void ContentFillsTheWindowAndControlsStayReachable(double width, double height, int steps) => Run(window =>
    {
        window.Width = width;
        window.Height = height;
        Settle(window);
        Zoom(window, steps);
        var scale = 1 + steps / 10d;
        var surface = On(window, Get<Control>(window, "MainSurface"));
        Close(new Rect(0, 0, width, height), surface);
        foreach (var name in new[] { "ProjectsToggle", "PreviewToggle", "HelpButton", "Composer" })
            AssertHit(window, Get<Control>(window, name));
        // Chat text, vector icons and the header all share the one scale.
        foreach (var name in new[] { "Composer", "ProjectsToggle", "HelpButton" })
            Assert.Equal(scale, Get<Control>(window, name).TransformToVisual(window)!.Value.M11, 6);
        // Content reflows into the smaller layout instead of running off the right edge.
        Assert.True(On(window, Get<Control>(window, "ChatPane")).Right <= width + 1);
        if (Get<Control>(window, "PreviewPane").IsVisible)
            Assert.True(On(window, Get<Control>(window, "PreviewPane")).Right <= width + 1);

        // A pane opened by hand still fits, whichever one was opened last.
        foreach (var (toggle, pane) in new[] { ("ProjectsToggle", "ProjectsPane"), ("PreviewToggle", "PreviewPane"), ("ProjectsToggle", "ProjectsPane") })
        {
            if (!Get<Control>(window, pane).IsVisible) Click(window, Get<Control>(window, toggle));
            Assert.True(Get<Control>(window, pane).IsVisible);
            var bounds = On(window, Get<Control>(window, pane));
            Assert.True(bounds.X >= -1 && bounds.Right <= width + 1, $"{pane} {bounds}");
        }
        AssertHit(window, Get<Control>(window, "ChatSearch"));
        AssertHit(window, Get<Control>(window, "SettingsButton"));
        Assert.True(Get<Control>(window, "ChatList").Bounds.Height > 40, $"{Get<Control>(window, "ChatList").Bounds}");
        Capture(window, $"chat-{width}-{steps}");
    });

    [AvaloniaFact]
    public void NativeWindowButtonsKeepTheirRoomAtEveryScale() => Run(window =>
    {
        if (!OperatingSystem.IsMacOS()) return;
        foreach (var steps in new[] { -5, 0, 10 })
        {
            Press(window, PhysicalKey.Digit0, Primary);
            Zoom(window, steps);
            Assert.True(On(window, Get<Control>(window, "ProjectsToggle")).X >= 83, $"{steps}");
            Assert.True(On(window, Get<Control>(window, "AppHeader")).Height >= 33, $"{steps}");
        }
    });

    [AvaloniaFact]
    public void EditorKeepsFocusSelectionAndAcceptsInput() => Run(window =>
    {
        var editor = Editor(window);
        editor.Text = "synthetic draft";
        editor.Focus();
        editor.SelectionStart = 1;
        editor.SelectionEnd = 5;
        Zoom(window, 4);
        Assert.Same(editor, Editor(window));
        Assert.True(editor.IsFocused);
        Assert.Equal("synthetic draft", editor.Text);
        Assert.Equal((1, 5), (editor.SelectionStart, editor.SelectionEnd));
        window.KeyTextInput("X");
        Assert.Equal("sXetic draft", editor.Text);

        // A click lands on the character drawn under the pointer.
        var presenter = editor.GetVisualDescendants().OfType<TextPresenter>().Single();
        var at = presenter.TextLayout.HitTestTextPosition(7);
        ClickAt(window, presenter.TranslatePoint(new Point(at.X + 1, at.Center.Y), window)!.Value);
        Assert.Equal(7, editor.CaretIndex);
    });

    [AvaloniaFact]
    public void ResizeAndSplitterDragFollowTheScaledLayout() => Run(window =>
    {
        Assert.True(Get<Control>(window, "ProjectsPane").IsVisible);
        Zoom(window, 5);
        // 1440 at 150% lays out as 960: the narrow arrangement, with the sidebar collapsed.
        Assert.False(Get<Control>(window, "ProjectsPane").IsVisible);
        window.Width = 1800;
        Settle(window);
        Assert.True(Get<Control>(window, "ProjectsPane").IsVisible);
        Close(new Rect(0, 0, 1800, 860), On(window, Get<Control>(window, "MainSurface")));

        var splitter = Get<GridSplitter>(window, "ProjectsSplitter");
        var before = On(window, splitter).Center;
        window.MouseMove(before);
        window.MouseDown(before, MouseButton.Left);
        for (var x = 5; x <= 30; x += 5) window.MouseMove(before + new Point(-x, 0), RawInputModifiers.LeftMouseButton);
        window.MouseUp(before + new Point(-30, 0), MouseButton.Left);
        Settle(window);
        Assert.Equal(before.X - 30, On(window, splitter).Center.X, 1.6);

        Press(window, PhysicalKey.Digit0, Primary);
        Assert.Equal(1, Scale(window), 6);
        Close(new Rect(0, 0, 1800, 860), On(window, Get<Control>(window, "MainSurface")));
    });

    [AvaloniaTheory]
    [InlineData(1440, 860, 4)]
    [InlineData(800, 650, 10)]
    public void SettingsHelpAndDropDownsScaleTogether(double width, double height, int steps) => Run(window =>
    {
        window.Width = width;
        window.Height = height;
        Press(window, PhysicalKey.Comma, Primary);
        // The chords work inside Settings and on top of Help.
        Zoom(window, steps - 1);
        Press(window, PhysicalKey.F1);
        Zoom(window, 1);
        var scale = 1 + steps / 10d;
        AssertHit(window, Get<Control>(window, "HelpClose"));
        Assert.Equal(scale, Get<Control>(window, "HelpCard").TransformToVisual(window)!.Value.M11, 6);
        var label = OperatingSystem.IsMacOS() ? "Cmd" : "Ctrl";
        Assert.Contains(Get<Control>(window, "HelpCard").GetVisualDescendants().OfType<TextBlock>(),
            t => t.Text is { } text && text.Contains($"{label}+plus") && text.Contains($"{label}+minus") && text.Contains($"{label}+0"));
        Click(window, Get<Control>(window, "HelpClose"));
        Assert.False(Get<Control>(window, "HelpOverlay").IsVisible);

        AssertHit(window, Get<Control>(window, "BackButton"));
        AssertHit(window, Get<Control>(window, "HelpButton"));
        var appearance = Get<StackPanel>(window, "SettingsMenu").Children.OfType<Button>().Single(b => Equals(b.Content, "Appearance"));
        appearance.BringIntoView();
        Settle(window);
        Click(window, appearance);
        var combo = Get<Control>(window, "PageHost").GetVisualDescendants().OfType<ComboBox>().First(c => c.IsEffectivelyVisible);
        combo.BringIntoView();
        Settle(window);
        Capture(window, $"settings-{width}-{steps}");
        Click(window, combo);
        Assert.True(combo.IsDropDownOpen);
        Settle(window);
        var item = combo.GetRealizedContainers().First();
        var popup = TopLevel.GetTopLevel(item)!;
        Assert.Equal(scale, item.TransformToVisual(popup)!.Value.M11, 6);
        // The chords also work while a drop-down has focus.
        Press(window, PhysicalKey.Minus, Primary);
        Assert.Equal(scale - .1, Scale(window), 6);
        combo.IsDropDownOpen = false;
        Click(window, Get<Control>(window, "BackButton"));
        Assert.False(Get<Control>(window, "SettingsRoot").IsVisible);
    });

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)] // The model popover uses the overlay layer.
    public void PopoverFollowsZoomWhileOpenAndToolTipsMatch(bool overlay) => Run(window =>
    {
        var help = Get<Control>(window, "HelpButton");
        Zoom(window, 5);
        var tip = new TextBlock { Text = "tip" };
        ToolTip.SetTip(help, tip);
        ToolTip.SetIsOpen(help, true);
        Settle(window);
        Assert.Equal(1.5, tip.TransformToVisual(TopLevel.GetTopLevel(tip)!)!.Value.M11, 6);
        ToolTip.SetIsOpen(help, false);
        var popover = new Popup { PlacementTarget = help, ShouldUseOverlayLayer = overlay, Child = new Border { Width = 100, Height = 40 } };
        ((Panel)help.Parent!).Children.Add(popover);
        popover.IsOpen = true;
        Settle(window);
        var child = popover.Child!;
        Assert.Equal(1.5, child.TransformToVisual(TopLevel.GetTopLevel(child)!)!.Value.M11, 6);
        Press(window, PhysicalKey.Equal, Primary);
        Assert.Equal(1.6, child.TransformToVisual(TopLevel.GetTopLevel(child)!)!.Value.M11, 6);
        popover.IsOpen = false;
    });

    [AvaloniaFact]
    public void PreviewKeepsItsOwnScale() => Run(window =>
    {
        var preview = Get<ImageSurface>(window, "PreviewSurface");
        var before = preview.View;
        Zoom(window, 3);
        Assert.Equal((before.Fit, before.Scale), (preview.View.Fit, preview.View.Scale));
        Assert.Equal(1.3, Scale(window), 6);
    });

    private static void Run(Action<MainWindow> test)
    {
        var window = new MainWindow { DataContext = new WorkspaceViewModel() };
        window.Show();
        try { Settle(window); test(window); }
        finally { window.Close(); }
    }

    private static T Get<T>(MainWindow window, string name) where T : Control => window.FindControl<T>(name)!;
    private static TextBox Editor(MainWindow window) => Assert.IsAssignableFrom<TextBox>(Get<ChatEditor>(window, "Composer").Child);
    private static double Scale(MainWindow window) => Get<Control>(window, "MainSurface").TransformToVisual(window)!.Value.M11;
    private static Rect On(MainWindow window, Control control) =>
        new Rect(control.Bounds.Size).TransformToAABB(control.TransformToVisual(window)!.Value);

    private static void Settle(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(); // Hit testing reads the rendered scene.
    }

    private static void Press(MainWindow window, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
        Settle(window);
    }

    private static void Zoom(MainWindow window, int steps)
    {
        for (var i = 0; i < Math.Abs(steps); i++) Press(window, steps > 0 ? PhysicalKey.Equal : PhysicalKey.Minus, Primary);
    }

    private static void AssertHit(MainWindow window, Control control)
    {
        var bounds = On(window, control);
        Assert.True(new Rect(window.ClientSize).Inflate(1).Contains(bounds), $"{control.Name} {bounds} outside {window.ClientSize}");
        var hit = window.InputHitTest(bounds.Center) as Visual;
        Assert.True(hit != null && (hit == control || control.IsVisualAncestorOf(hit)), $"{control.Name} at {bounds}: hit {hit}");
    }

    private static void Click(MainWindow window, Control control)
    {
        AssertHit(window, control);
        ClickAt(window, On(window, control).Center);
    }

    private static void ClickAt(MainWindow window, Point point)
    {
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Settle(window);
    }

    private static void Close(Rect expected, Rect actual)
    {
        Assert.Equal(expected.X, actual.X, 1.0);
        Assert.Equal(expected.Y, actual.Y, 1.0);
        Assert.Equal(expected.Right, actual.Right, 1.0);
        Assert.Equal(expected.Bottom, actual.Bottom, 1.0);
    }

    private static void Capture(MainWindow window, string name)
    {
        if (Environment.GetEnvironmentVariable("CERCANO_ZOOM_CAPTURE") is not { Length: > 0 } folder) return;
        window.CaptureRenderedFrame()?.Save(Path.Combine(folder, name + ".png"));
    }
}
