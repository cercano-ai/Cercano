using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

/// <summary>
/// Design A of docs/features/desktop/recap-comps.html: the sidebar and main chat recap headers
/// fold their recap to a slim 36 DIP header with a Lime ▾/▸ disclosure. Folding is independent
/// per recap, separate from Jump to latest, and remembered across restarts in a temp folder.
/// </summary>
public sealed class RecapFoldWindowTests
{
    private const string MainText = "Reviewed the fold design and kept Jump to latest separate from the recap header.";

    [AvaloniaFact]
    public async Task SidebarFoldReclaimsSpaceForTheChatListAndReopensAtFullHeight()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model) = (f.Window, f.Model);
        var recap = Named<Border>(window, "SidebarRecap");
        var list = Assert.Single(Named<Grid>(window, "ProjectsPane").GetVisualDescendants().OfType<ListBox>(), l => l.Name == "ChatList");
        var toggle = Named<Button>(window, "SidebarRecapToggle");
        var body = Named<ScrollViewer>(window, "SidebarRecapBody");

        // Expanded by default at the existing 150 DIP height.
        Assert.True(window.SidebarRecapExpanded);
        Assert.Equal(150, recap.Bounds.Height, 1);
        Assert.True(body.IsEffectivelyVisible);
        AssertDisclosure(window, "SidebarRecapDisclosure", toggle, expanded: true, "sidebar recap");
        AssertHeaderGeometry(window, "SidebarRecapHeader", toggle);
        var listExpanded = list.Bounds.Height;

        Click(window, toggle);
        Assert.False(window.SidebarRecapExpanded);
        Assert.False(body.IsEffectivelyVisible);
        Assert.InRange(recap.Bounds.Height, 36, 37.5); // Header plus its 1 DIP divider.
        Assert.True(toggle.IsEffectivelyVisible);
        AssertDisclosure(window, "SidebarRecapDisclosure", toggle, expanded: false, "sidebar recap");
        AssertHeaderGeometry(window, "SidebarRecapHeader", toggle);
        Assert.Equal(listExpanded + (150 - recap.Bounds.Height), list.Bounds.Height, 1);

        // Changing chats and hovering rows never reopen it.
        model.Selected = model.Chats.Single(c => c.Id == "two");
        await model.HistoryLoaded;
        Settle(window);
        Hover(window, ChatButton(window, "First"));
        Assert.False(window.SidebarRecapExpanded);
        Assert.False(body.IsEffectivelyVisible);
        Assert.InRange(recap.Bounds.Height, 36, 37.5);

        Click(window, toggle);
        Assert.True(window.SidebarRecapExpanded);
        Assert.Equal(150, recap.Bounds.Height, 1);
        Assert.Equal(listExpanded, list.Bounds.Height, 1);
        Assert.True(body.IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public async Task MainFoldReclaimsHeightKeepsSelectionAndNeverAutoOpens()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model) = (f.Window, f.Model);
        var toggle = Named<Button>(window, "MainRecapToggle");
        var text = Named<SelectableTextBlock>(window, "MainRecapText");
        var history = Named<HistoryView>(window, "MainHistory");
        Assert.True(window.MainRecapExpanded);
        Assert.True(text.IsEffectivelyVisible);
        Assert.Equal(MainText, text.Text);
        AssertDisclosure(window, "MainRecapDisclosure", toggle, expanded: true, "chat recap");
        AssertHeaderGeometry(window, "MainRecapHeader", toggle);
        var historyExpanded = history.Bounds.Height;
        var textHeight = text.Bounds.Height;

        // Text stays selectable.
        text.SelectAll();
        Assert.Equal(MainText, text.SelectedText);
        text.ClearSelection();

        Click(window, toggle);
        Assert.False(window.MainRecapExpanded);
        Assert.False(text.IsEffectivelyVisible);
        Assert.True(toggle.IsEffectivelyVisible);
        AssertDisclosure(window, "MainRecapDisclosure", toggle, expanded: false, "chat recap");
        AssertHeaderGeometry(window, "MainRecapHeader", toggle);
        Assert.Equal(historyExpanded + textHeight, history.Bounds.Height, 1);

        model.Selected = model.Chats.Single(c => c.Id == "two");
        await model.HistoryLoaded;
        Settle(window);
        Hover(window, ChatButton(window, "First"));
        Assert.True(model.HasRecap);
        Assert.False(window.MainRecapExpanded);
        Assert.False(text.IsEffectivelyVisible);

        Click(window, toggle);
        Assert.True(text.IsEffectivelyVisible);
        Assert.Equal(model.Recap, text.Text);
        text.SelectAll();
        Assert.Equal(model.Recap, text.SelectedText);
    }

    [AvaloniaFact]
    public async Task HeadersToggleFromTheKeyboardAndFoldIndependently()
    {
        await using var f = await Fixture.StartAsync();
        var window = f.Window;
        var side = Named<Button>(window, "SidebarRecapToggle");
        var main = Named<Button>(window, "MainRecapToggle");
        Assert.True(side.Focusable && side.IsTabStop && main.Focusable && main.IsTabStop);

        Assert.True(side.Focus(NavigationMethod.Tab));
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Settle(window);
        Assert.False(window.SidebarRecapExpanded);
        Assert.True(window.MainRecapExpanded);
        Assert.True(Named<SelectableTextBlock>(window, "MainRecapText").IsEffectivelyVisible);

        Assert.True(main.Focus(NavigationMethod.Tab));
        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
        Settle(window);
        Assert.False(window.MainRecapExpanded);
        Assert.False(window.SidebarRecapExpanded);

        Click(window, side);
        Assert.True(window.SidebarRecapExpanded);
        Assert.False(window.MainRecapExpanded);
        Assert.True(Named<ScrollViewer>(window, "SidebarRecapBody").IsEffectivelyVisible);
        Assert.False(Named<SelectableTextBlock>(window, "MainRecapText").IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public async Task JumpToLatestWorksWhetherTheRecapIsFoldedOrNot()
    {
        await using var f = await Fixture.StartAsync();
        var window = f.Window;
        var transcript = Assert.IsType<TranscriptControl>(Named<HistoryView>(window, "MainHistory").Content);
        var jump = Named<Button>(window, "MainJumpToLatest");
        var toggle = Named<Button>(window, "MainRecapToggle");

        foreach (var expanded in new[] { true, false, true })
        {
            if (window.MainRecapExpanded != expanded) Click(window, toggle);
            Assert.Equal(expanded, window.MainRecapExpanded);
            transcript.ScrollToRow(10);
            Settle(window);
            Assert.False(transcript.Following);
            Assert.True(jump.IsEffectivelyVisible);
            Assert.Equal(expanded, window.MainRecapExpanded); // Showing the arrow never changes the fold.
            Assert.True(InWindow(window, jump).Intersect(InWindow(window, Named<Control>(window, "MainRecapHeader"))).Width <= 0.5, "arrow must not cover the header");

            Click(window, jump);
            Assert.True(transcript.Following);
            Assert.False(jump.IsEffectivelyVisible);
            Assert.Equal(expanded, window.MainRecapExpanded); // Jumping never changes the fold.
        }
    }

    [AvaloniaFact]
    public async Task BothFoldsSurviveRestartIndependently()
    {
        var dir = Directory.CreateTempSubdirectory("cercano-recap-fold-");
        var path = System.IO.Path.Combine(dir.FullName, "recap.json");
        try
        {
            // Missing file: both expanded, and loading does not write.
            await using (var first = await Fixture.StartAsync(path))
            {
                Assert.True(first.Window.SidebarRecapExpanded);
                Assert.True(first.Window.MainRecapExpanded);
                Assert.False(File.Exists(path));
                Click(first.Window, Named<Button>(first.Window, "SidebarRecapToggle"));
            }
            Assert.Equal((false, true), Saved(path));

            await using (var second = await Fixture.StartAsync(path))
            {
                Assert.False(second.Window.SidebarRecapExpanded);
                Assert.True(second.Window.MainRecapExpanded);
                Assert.InRange(Named<Border>(second.Window, "SidebarRecap").Bounds.Height, 36, 37.5);
                Assert.Equal("▸", Named<TextBlock>(second.Window, "SidebarRecapDisclosure").Text);
                Click(second.Window, Named<Button>(second.Window, "SidebarRecapToggle"));
                Click(second.Window, Named<Button>(second.Window, "MainRecapToggle"));
            }
            Assert.Equal((true, false), Saved(path));

            await using (var third = await Fixture.StartAsync(path))
            {
                Assert.True(third.Window.SidebarRecapExpanded);
                Assert.False(third.Window.MainRecapExpanded);
                Assert.False(Named<SelectableTextBlock>(third.Window, "MainRecapText").IsEffectivelyVisible);
                Assert.Equal("▸", Named<TextBlock>(third.Window, "MainRecapDisclosure").Text);
            }

            // Unreadable settings fall back to expanded.
            File.WriteAllText(path, "not json");
            await using (var fourth = await Fixture.StartAsync(path))
            {
                Assert.True(fourth.Window.SidebarRecapExpanded);
                Assert.True(fourth.Window.MainRecapExpanded);
            }
        }
        finally { dir.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData("SidebarRecapToggle")]
    [InlineData("MainRecapToggle")]
    public async Task PressingTheHeaderNeverBouncesOrShrinksIt(string name)
    {
        // Fluent scales pressed buttons to 0.98 with an animated transition; the recap triangle
        // buttons are flat, so a press must keep the rendered size and position unchanged.
        await using var f = await Fixture.StartAsync();
        var window = f.Window;
        var toggle = Named<Button>(window, name);
        var expanded = IsExpanded(window, name);
        Settle(window);
        var rest = Rendered(window, toggle);
        var point = rest.Center;

        window.MouseMove(point);
        Settle(window);
        Assert.Equal(rest, Rendered(window, toggle));
        window.MouseDown(point, MouseButton.Left);
        Assert.True(toggle.IsPressed);
        // Sample across the Fluent transition window (about 167 ms) while the pointer is held.
        var frames = new List<string>();
        var moved = false;
        for (var i = 0; i < 20; i++)
        {
            Thread.Sleep(15);
            Settle(window);
            var held = Rendered(window, toggle);
            var identity = toggle.RenderTransform is null || toggle.RenderTransform.Value.IsIdentity;
            moved |= !rest.Equals(held) || !identity;
            frames.Add($"held {i}: {held.Width:0.###}x{held.Height:0.###}@{held.X:0.###},{held.Y:0.###}");
        }
        window.MouseUp(point, MouseButton.Left);
        Assert.False(toggle.IsPressed);
        Assert.NotEqual(expanded, IsExpanded(window, name)); // The intended fold still happens.
        for (var i = 0; i < 20; i++)
        {
            Thread.Sleep(15);
            Settle(window);
            var released = Rendered(window, toggle);
            var identity = toggle.RenderTransform is null || toggle.RenderTransform.Value.IsIdentity;
            moved |= rest.Size != released.Size || !identity;
            frames.Add($"released {i}: {released.Width:0.###}x{released.Height:0.###}");
        }
        Assert.False(moved, $"{name} rest {rest.Width}x{rest.Height}; " + string.Join("; ", frames));
    }

    [AvaloniaTheory]
    [InlineData("SidebarRecapToggle", "SidebarRecapHeader", "SidebarRecapLabel", "SidebarRecapTitle")]
    [InlineData("MainRecapToggle", "MainRecapHeader", "MainRecapLabel", null)]
    public async Task OnlyTheTriangleIsAHitTargetAndHeaderTextStaysPut(string name, string headerName, string labelName, string? titleName)
    {
        await using var f = await Fixture.StartAsync();
        var window = f.Window;
        var toggle = Named<Button>(window, name);
        var header = Named<Control>(window, headerName);
        var glyph = Assert.Single(toggle.GetVisualDescendants().OfType<TextBlock>(), t => t.Classes.Contains("recap-glyph"));
        var texts = new[] { labelName, titleName }.OfType<string>().Select(n => Named<SelectableTextBlock>(window, n)).ToArray();
        Settle(window);

        // Header and triangle geometry are separate: a 36 DIP row holding a small square button.
        var headerBox = InWindow(window, header);
        var toggleBox = InWindow(window, toggle);
        var glyphBox = InWindow(window, glyph);
        Assert.Equal(36, headerBox.Height, 1);
        Assert.InRange(toggleBox.Width, 20, 28);
        Assert.InRange(toggleBox.Height, 20, 28);
        Assert.True(headerBox.Contains(toggleBox), $"{name} {toggleBox} must sit inside {headerBox}");
        Assert.True(headerBox.Width > toggleBox.Width * 4, "the header row is much wider than the triangle");
        Assert.True(toggleBox.Contains(glyphBox), "the glyph sits inside its hit area");
        Assert.InRange(glyphBox.Left - toggleBox.Left, 3, 8); // Modest invisible padding around the 14 DIP glyph.
        Assert.InRange(toggleBox.Right - glyphBox.Right, 3, 8);
        foreach (var text in texts)
            Assert.True(InWindow(window, text).Intersect(toggleBox).Width <= 0, $"{text.Name} is outside the triangle");
        var rest = texts.Select(t => InWindow(window, t)).ToArray();
        var relative = Relative(window, header, texts, toggle);

        // Real clicks on each text, on bare header background, and just outside the triangle do nothing.
        var misses = texts.Select(t => InWindow(window, t).Center).ToList();
        misses.Add(new Point(toggleBox.Right + 1.5, toggleBox.Center.Y));
        misses.Add(new Point(toggleBox.Center.X, headerBox.Top + 2));
        misses.Add(new Point(InWindow(window, texts[0]).Right + 4, headerBox.Center.Y));
        foreach (var point in misses)
        {
            ClickAt(window, point);
            Assert.True(IsExpanded(window, name), $"clicking {point} outside the triangle must not fold");
            Assert.Equal(rest, texts.Select(t => InWindow(window, t)).ToArray()); // Text stays put.
        }

        // Dragging across the text selects it and never folds; dragging header background neither folds.
        foreach (var text in texts)
        {
            var box = InWindow(window, text);
            Drag(window, new Point(box.Left + 1, box.Center.Y), new Point(box.Right - 1, box.Center.Y));
            Assert.True(IsExpanded(window, name), $"dragging {text.Name} must not fold");
            Assert.False(string.IsNullOrEmpty(text.SelectedText), $"{text.Name} must be selectable by dragging");
            Assert.StartsWith(text.SelectedText, text.Text);
            text.ClearSelection();
            Settle(window);
            Assert.Equal(rest, texts.Select(t => InWindow(window, t)).ToArray());
        }
        Drag(window, new Point(toggleBox.Right + 1.5, headerBox.Top + 2), new Point(headerBox.Right - 2, headerBox.Top + 2));
        Assert.True(IsExpanded(window, name));

        // Hover and focus feedback stay confined to the small button.
        window.MouseMove(InWindow(window, texts[0]).Center);
        Settle(window);
        Assert.False(toggle.IsPointerOver);
        var hit = Assert.Single(toggle.GetVisualDescendants().OfType<Border>(), b => b.Name == "PART_Hit");
        Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(hit.Background).Color);
        window.MouseMove(new Point(toggleBox.Left + 1.5, toggleBox.Center.Y)); // Padding, not the glyph.
        Settle(window);
        Assert.True(toggle.IsPointerOver);
        Assert.True(window.TryFindResource("SidebarHover", window.ActualThemeVariant, out var hover));
        Assert.Equal(((ISolidColorBrush)hover!).Color, Assert.IsAssignableFrom<ISolidColorBrush>(hit.Background).Color);
        Assert.Equal(toggleBox, InWindow(window, hit));
        Assert.NotNull(toggle.Cursor);
        Assert.Null(header.Cursor); // The header row keeps the default pointer; only the button shows a hand.
        Assert.True(toggle.Focus(NavigationMethod.Tab));
        Settle(window);
        Assert.True(window.TryFindResource("Gold", window.ActualThemeVariant, out var gold));
        Assert.Equal(((ISolidColorBrush)gold!).Color, Assert.IsAssignableFrom<ISolidColorBrush>(hit.BorderBrush).Color);
        Assert.Null(toggle.FocusAdorner); // No overlay that could swallow padding clicks or outgrow the button.
        Assert.Same(hit, window.InputHitTest(new Point(toggleBox.Left + 1.5, toggleBox.Center.Y)));

        // The invisible padding is part of the target (even while focused): clicks beside the glyph
        // fold. The bottom-anchored header may move as its recap folds, but within the header the
        // triangle and text never shift, and the row stays 36 DIP.
        ClickAt(window, new Point(toggleBox.Left + 1.5, toggleBox.Center.Y));
        Assert.False(IsExpanded(window, name));
        Assert.Equal(relative, Relative(window, header, texts, toggle));
        Assert.Equal(36, InWindow(window, header).Height, 1);
        var folded = InWindow(window, toggle);
        ClickAt(window, new Point(folded.Center.X, folded.Top + 1.5));
        Assert.True(IsExpanded(window, name));
        Assert.Equal(relative, Relative(window, header, texts, toggle));
        Assert.Equal(toggleBox, InWindow(window, toggle));
    }

    private static Rect[] Relative(Window window, Control header, SelectableTextBlock[] texts, Button toggle)
    {
        var origin = InWindow(window, header).TopLeft;
        return texts.Cast<Control>().Append(toggle).Select(c => InWindow(window, c).Translate(-(Vector)origin)).ToArray();
    }

    private static bool IsExpanded(MainWindow window, string name) =>
        name == "SidebarRecapToggle" ? window.SidebarRecapExpanded : window.MainRecapExpanded;

    private static Rect Rendered(Window window, Control control)
    {
        var transform = control.TransformToVisual(window);
        Assert.True(transform.HasValue, $"{control} must be attached");
        return new Rect(control.Bounds.Size).TransformToAABB(transform.Value);
    }

    private static (bool, bool) Saved(string path)
    {
        var root = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path)).RootElement;
        return (root.GetProperty("SidebarExpanded").GetBoolean(), root.GetProperty("MainExpanded").GetBoolean());
    }

    private static void AssertDisclosure(Window window, string name, Button toggle, bool expanded, string what)
    {
        var glyph = Named<TextBlock>(window, name);
        Assert.Equal(expanded ? "▾" : "▸", glyph.Text);
        Assert.Equal(expanded ? "Recap expanded" : "Recap collapsed", AutomationProperties.GetName(glyph));
        Assert.True(window.TryFindResource("Lime", window.ActualThemeVariant, out var lime));
        Assert.Equal(((ISolidColorBrush)lime!).Color, Assert.IsAssignableFrom<ISolidColorBrush>(glyph.Foreground).Color);
        var action = (expanded ? "Collapse " : "Expand ") + what;
        Assert.Equal(action, AutomationProperties.GetName(toggle));
        Assert.Equal(action, ToolTip.GetTip(toggle));
        Assert.True(glyph.GetVisualAncestors().Contains(toggle), "the disclosure is the clickable button");
    }

    // The header row is 36 DIP; the button inside it is only the small triangle target.
    private static void AssertHeaderGeometry(Window window, string headerName, Button toggle)
    {
        var header = InWindow(window, Named<Control>(window, headerName));
        var button = InWindow(window, toggle);
        Assert.Equal(36, header.Height, 1);
        Assert.Equal(24, button.Width, 1);
        Assert.Equal(24, button.Height, 1);
        Assert.True(header.Contains(button), $"{toggle.Name} {button} must sit inside {header}");
        Assert.Equal(header.Center.Y, button.Center.Y, 1);
    }

    private static Button ChatButton(Window window, string title)
    {
        window.UpdateLayout();
        return Named<Grid>(window, "ProjectsPane").GetVisualDescendants().OfType<Button>()
            .First(b => b.IsEffectivelyVisible && b.Content is TextBlock t && t.Text == title);
    }

    private static void Hover(Window window, Control control)
    {
        window.MouseMove(InWindow(window, control).Center);
        Settle(window);
    }

    private static void Click(Window window, Control control)
    {
        Settle(window);
        ClickAt(window, InWindow(window, control).Center);
    }

    private static void ClickAt(Window window, Point point)
    {
        Settle(window);
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Settle(window);
    }

    private static void Drag(Window window, Point from, Point to)
    {
        Settle(window);
        window.MouseMove(from);
        window.MouseDown(from, MouseButton.Left);
        for (var i = 1; i <= 4; i++)
            window.MouseMove(new Point(from.X + (to.X - from.X) * i / 4, from.Y + (to.Y - from.Y) * i / 4), RawInputModifiers.LeftMouseButton);
        window.MouseUp(to, MouseButton.Left);
        Settle(window);
    }

    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }

    private static Rect InWindow(Window window, Control control)
    {
        var origin = control.TranslatePoint(default, window);
        Assert.True(origin.HasValue, $"{control} must be attached");
        return new Rect(origin.Value, control.Bounds.Size);
    }

    private static T Named<T>(Window window, string name) where T : Control =>
        Assert.IsAssignableFrom<T>(window.FindControl<T>(name));

    private sealed class Fixture : IAsyncDisposable
    {
        public required MainWindow Window { get; init; }
        public required WorkspaceViewModel Model { get; init; }
        private DirectoryInfo? root;
        private Session? session;

        public static async Task<Fixture> StartAsync(string? settings = null)
        {
            var root = Directory.CreateTempSubdirectory("desktop-recap-fold-");
            var project = System.IO.Path.Combine(root.FullName, "project");
            var now = DateTimeOffset.UtcNow;
            var session = new Session([
                new("one", "First", project, MainText, now),
                new("two", "Second", project, "The second chat has its own recap.", now)
            ]);
            var model = new WorkspaceViewModel();
            await model.LoadAsync(session, "fixture", CancellationToken.None);
            await model.ConfigureNavigationAsync("fixture", new ChatNavigation(System.IO.Path.Combine(root.FullName, "navigation.json")));
            model.ToggleProject(project); // Folders start folded.
            model.Selected = model.Chats.Single(c => c.Id == "one");
            await model.HistoryLoaded;
            var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
            if (settings != null) window.LoadRecapFolds(settings);
            window.Show();
            Settle(window);
            for (var i = 0; i < 100; i++)
                model.Transcript.Append(new($"row-{i}", TranscriptKind.Assistant, $"Synthetic message {i}"));
            Settle(window);
            return new() { Window = window, Model = model, root = root, session = session };
        }

        public ValueTask DisposeAsync()
        {
            Window.Close();
            session?.Dispose();
            root?.Delete(recursive: true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Session(IReadOnlyList<ChatSummary> chats) : IAgentSession
    {
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult(chats);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            yield return new(false, [new() { Id = $"{id}-turn", Role = "assistant", Content = $"History for {id}" }]);
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
