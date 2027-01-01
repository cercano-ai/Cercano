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
        var list = Assert.Single(Named<Grid>(window, "ProjectsPane").GetVisualDescendants().OfType<ListBox>());
        var toggle = Named<Button>(window, "SidebarRecapToggle");
        var body = Named<ScrollViewer>(window, "SidebarRecapBody");

        // Expanded by default at the existing 150 DIP height.
        Assert.True(window.SidebarRecapExpanded);
        Assert.Equal(150, recap.Bounds.Height, 1);
        Assert.True(body.IsEffectivelyVisible);
        AssertDisclosure(window, "SidebarRecapDisclosure", toggle, expanded: true, "sidebar recap");
        Assert.Equal(36, toggle.Bounds.Height, 1);
        var listExpanded = list.Bounds.Height;

        Click(window, toggle);
        Assert.False(window.SidebarRecapExpanded);
        Assert.False(body.IsEffectivelyVisible);
        Assert.InRange(recap.Bounds.Height, 36, 37.5); // Header plus its 1 DIP divider.
        Assert.True(toggle.IsEffectivelyVisible);
        AssertDisclosure(window, "SidebarRecapDisclosure", toggle, expanded: false, "sidebar recap");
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
        Assert.Equal(36, toggle.Bounds.Height, 1);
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
            Assert.True(InWindow(window, jump).Intersect(InWindow(window, toggle)).Width <= 0.5, "arrow must not cover the header");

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
        // Fluent scales pressed buttons to 0.98 with an animated transition; the recap headers are
        // flat full-width rows, so a press must keep the rendered size and position unchanged.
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
        Assert.True(glyph.GetVisualAncestors().Contains(toggle), "the disclosure is part of the clickable header");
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
        var point = InWindow(window, control).Center;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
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
