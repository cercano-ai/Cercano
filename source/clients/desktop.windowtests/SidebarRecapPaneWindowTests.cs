using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;
using Path = Avalonia.Controls.Shapes.Path;

namespace Cercano.Desktop.WindowTests;

/// <summary>
/// Design B (docs/features/desktop/transcript/sidebar-options.png, middle panel):
/// a fixed recap pane at the bottom of the sidebar, outside the scrolling chat list,
/// previews the hovered or focused chat and otherwise shows the selected chat.
/// </summary>
public sealed class SidebarRecapPaneWindowTests
{
    private const string LongRecap = "163 tests and 9 replays passed. 4 reports reviewed. Collision checks started. " +
        "Still open: outside write and clearance limits. Wrapped recap text keeps going so it needs several lines to read.";

    [AvaloniaFact]
    public async Task FixedRecapPaneSitsBelowTheChatListAndShowsTheSelectedChat()
    {
        await using var fixture = await Fixture.StartAsync();
        var window = fixture.Window;
        var pane = Named<Grid>(window, "ProjectsPane");
        var list = Assert.Single(pane.GetVisualDescendants().OfType<ListBox>());
        var recap = Named<Border>(window, "SidebarRecap");

        // Outside the scrolling list, between the list and Settings, inside the sidebar.
        Assert.False(recap.GetVisualAncestors().Contains(list));
        Assert.True(recap.GetVisualAncestors().Contains(pane));
        var listBox = InWindow(window, list);
        var recapBox = InWindow(window, recap);
        var settings = InWindow(window, Named<Button>(window, "SettingsButton"));
        Assert.True(recapBox.Top >= listBox.Bottom - 0.5, $"recap {recapBox} must start below list {listBox}");
        Assert.True(recapBox.Bottom <= settings.Top + 0.5, $"recap {recapBox} must end above Settings {settings}");
        Assert.InRange(recapBox.Height, 80, 220);
        Assert.InRange(recapBox.Width, InWindow(window, pane).Width - 1, double.MaxValue);

        // Header: previewed chat title and RECAP; body wraps inside the pane.
        Assert.Equal("Traffic Lab", Named<TextBlock>(window, "SidebarRecapTitle").Text);
        Assert.Contains(recap.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "RECAP" && t.IsEffectivelyVisible);
        var text = Named<TextBlock>(window, "SidebarRecapText");
        Assert.Equal(LongRecap, text.Text);
        Assert.Equal(TextWrapping.Wrap, text.TextWrapping);
        Assert.True(text.Bounds.Height > text.FontSize * 2.5, $"recap should wrap to several lines, height {text.Bounds.Height}");
        Assert.True(InWindow(window, text).Right <= recapBox.Right + 0.5);

        // Hovering into or out of chats must never resize the bounded pane or the list.
        var heights = (recapBox.Height, listBox.Height);
        Hover(window, ChatButton(window, "General"));
        Assert.Equal("No recap yet.", Named<TextBlock>(window, "SidebarRecapText").Text);
        Assert.Equal(heights, (InWindow(window, recap).Height, InWindow(window, list).Height));
    }

    [AvaloniaFact]
    public async Task PointerHoverPreviewsWithoutSelectingNavigatingOrMovingTheList()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model) = (fixture.Window, fixture.Model);
        var list = Assert.Single(Named<Grid>(window, "ProjectsPane").GetVisualDescendants().OfType<ListBox>());
        var scroll = Assert.IsType<ScrollViewer>(list.GetVisualDescendants().OfType<ScrollViewer>().First());
        Assert.True(scroll.Extent.Height > scroll.Viewport.Height, "fixture must make the chat list scroll");
        scroll.Offset = new Vector(0, 40);
        window.UpdateLayout();
        var offset = scroll.Offset;
        var selected = model.Selected;
        var transcript = model.Transcript;
        var containers = list.GetRealizedContainers().ToArray();
        var changes = new List<string?>();
        model.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        Hover(window, ChatButton(window, "Model + Animation"));
        Assert.Equal("Model + Animation", Named<TextBlock>(window, "SidebarRecapTitle").Text);
        Assert.Equal("Updated the animation timing.", Named<TextBlock>(window, "SidebarRecapText").Text);
        Assert.Same(selected, model.Selected);
        Assert.Same(transcript, model.Transcript);
        Assert.Equal(offset, scroll.Offset);
        Assert.Equal(containers, list.GetRealizedContainers().ToArray());
        Assert.DoesNotContain(nameof(model.Sidebar), changes);
        Assert.DoesNotContain(nameof(model.Selected), changes);
        Assert.Single(SelectedRows(window));

        // Leaving the list restores the selected chat's recap.
        window.MouseMove(new Point(InWindow(window, Named<Grid>(window, "ProjectsPane")).Right + 200, 300));
        window.UpdateLayout();
        Assert.Equal("Traffic Lab", Named<TextBlock>(window, "SidebarRecapTitle").Text);
        Assert.Equal(LongRecap, Named<TextBlock>(window, "SidebarRecapText").Text);
        Assert.Equal(offset, scroll.Offset);
        Assert.Same(selected, model.Selected);
    }

    [AvaloniaFact]
    public async Task KeyboardFocusPreviewsAndFocusExitRestoresTheSelectedChat()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model) = (fixture.Window, fixture.Model);
        var selected = model.Selected;

        Assert.True(ChatButton(window, "Terrain").Focus(NavigationMethod.Tab));
        Settle(window);
        Assert.Equal("Terrain", Named<TextBlock>(window, "SidebarRecapTitle").Text);
        Assert.Equal("Compared two height maps.", Named<TextBlock>(window, "SidebarRecapText").Text);
        Assert.Same(selected, model.Selected);

        Assert.True(ChatButton(window, "General").Focus(NavigationMethod.Tab));
        Settle(window);
        Assert.Equal("General", Named<TextBlock>(window, "SidebarRecapTitle").Text);
        Assert.Equal("No recap yet.", Named<TextBlock>(window, "SidebarRecapText").Text);

        Assert.True(Named<TextBox>(window, "ChatSearch").Focus(NavigationMethod.Tab));
        Settle(window);
        Assert.Equal("Traffic Lab", Named<TextBlock>(window, "SidebarRecapTitle").Text);
        Assert.Same(selected, model.Selected);
    }

    [AvaloniaFact]
    public async Task RowsAreCompactWithActiveChatHighlightsPinInMenuAndProjectPathSecondary()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model) = (fixture.Window, fixture.Model);
        var pane = Named<Grid>(window, "ProjectsPane");

        // The floating recap tooltip is gone.
        Assert.DoesNotContain(pane.GetVisualDescendants().OfType<Control>(), c => ToolTip.GetTip(c) is TextBlock);

        // Compact rows.
        var general = InWindow(window, ChatButton(window, "General"));
        var routing = InWindow(window, ChatButton(window, "Motile Unit Routing"));
        Assert.InRange(routing.Top - general.Top, 18, 30);

        // Both copies of the clicked chat highlight; the list adds no selection fill of its own.
        Click(window, ChatButton(window, "General"));
        await model.HistoryLoaded;
        Settle(window);
        Assert.Equal("General", model.Selected?.Title);
        var rows = SelectedRows(window).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Contains(row.GetVisualDescendants().OfType<Button>(),
            b => b.Content is TextBlock { Text: "General" }));
        foreach (var item in pane.GetVisualDescendants().OfType<ListBoxItem>())
        {
            var presenter = item.GetVisualDescendants().OfType<ContentPresenter>().First(p => p.Name == "PART_ContentPresenter");
            Assert.True(presenter.Background is null or ISolidColorBrush { Color.A: 0 },
                $"list item [{string.Join(",", item.Classes)}] paints {presenter.Background}");
        }

        // The … menu still supports pinning alongside the direct row button.
        Assert.DoesNotContain(RowPins(window), b => b.Classes.Contains("pinned"));
        Hover(window, ChatButton(window, "Terrain"));
        var actions = ActionsButton(window, "Terrain");
        var flyout = Assert.IsType<MenuFlyout>(actions.Flyout);
        flyout.ShowAt(actions);
        Settle(window);
        var items = flyout.Items.OfType<MenuItem>().ToArray();
        Assert.Contains(items, m => Equals(m.Header, "Rename…"));
        Assert.Equal("Pin", items[0].Header);
        Assert.NotNull(items[0].Command);
        items[0].Command!.Execute(null);
        flyout.Hide();
        Settle(window);
        Assert.Contains(model.Sidebar, e => e.Pinned && e.Chat?.Title == "Terrain");
        var visiblePin = Assert.Single(RowPins(window), b => b.Classes.Contains("pinned"));
        Assert.Equal("Unpin chat", AutomationProperties.GetName(visiblePin));
        Hover(window, ChatButton(window, "Terrain"));
        var pinnedActions = ActionsButton(window, "Terrain");
        ((MenuFlyout)pinnedActions.Flyout!).ShowAt(pinnedActions);
        Settle(window);
        Assert.Equal("Unpin", Assert.IsType<MenuFlyout>(pinnedActions.Flyout).Items.OfType<MenuItem>().First().Header);
        ((MenuFlyout)pinnedActions.Flyout!).Hide();
        Settle(window);
        Hover(window, ChatButton(window, "Terrain"));
        Click(window, visiblePin);
        Settle(window);
        Assert.DoesNotContain(RowPins(window), b => b.Classes.Contains("pinned"));

        // Project name is primary (Gold); its path is muted secondary text.
        var header = Assert.Single(VisibleButtons(window), b => AutomationProperties.GetName(b) == $"Collapse {fixture.Lunie}");
        var texts = header.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).ToArray();
        var name = Assert.Single(texts, t => t.Text?.EndsWith("lunie") == true && t.Text?.Contains('/') != true);
        var path = Assert.Single(texts, t => t.Text == "~/git_repos/lunie");
        Assert.Equal(Brush(window, "Gold"), name.Foreground);
        Assert.Equal(Brush(window, "Muted"), path.Foreground);
        Assert.True(InWindow(window, path).Left > InWindow(window, name).Left);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirectPinClicksRoundTripFromRecentsAndFolderWithoutNavigating(bool fromRecents)
    {
        const string identity = "pin-fixture";
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        var root = Directory.CreateTempSubdirectory("desktop-sidebar-pin-");
        using var session = new Session([
            new("active", "Active", "fixture-project", "Active recap"),
            new("target", "Target", "fixture-project", "Target recap")
        ]);
        var model = new WorkspaceViewModel();
        var window = new MainWindow { DataContext = model,
            RequestedThemeVariant = fromRecents ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light };
        try
        {
            var file = System.IO.Path.Combine(root.FullName, "navigation.json");
            var navigation = new ChatNavigation(file);
            navigation.RecordExplicitOpen(scope, "target");
            await model.LoadAsync(session, "fixture", CancellationToken.None);
            await model.ConfigureNavigationAsync(identity, navigation);
            model.Selected = model.Chats.Single(c => c.Id == "active");
            await model.HistoryLoaded;
            model.Draft = "Unsent draft";
            var selected = model.Selected;
            var transcript = model.Transcript;
            var changes = new List<string?>();
            model.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
            window.Show();
            Settle(window);
            var outside = InWindow(window, Named<Grid>(window, "ProjectsPane")).TopRight + new Vector(40, 160);
            window.MouseMove(outside);
            Settle(window);

            Button[] TargetPins() => RowPins(window).Where(b => b.DataContext is SidebarEntry { Chat.Id: "target" })
                .OrderBy(b => InWindow(window, PinRow(b)).Top).ToArray();
            void AssertNoNavigation(bool pinned)
            {
                Assert.Same(selected, model.Selected);
                Assert.Same(transcript, model.Transcript);
                Assert.Equal("Unsent draft", model.Draft);
                Assert.DoesNotContain(nameof(model.Selected), changes);
                Assert.Single(SelectedRows(window));
                var saved = new ChatNavigation(file).Get(scope);
                Assert.Equal(new[] { "target" }, saved.Recents);
                Assert.Equal(pinned ? new[] { "target" } : Array.Empty<string>(), saved.Pins);
            }

            var copies = TargetPins();
            Assert.Equal(2, copies.Length);
            Assert.True(Assert.IsType<SidebarEntry>(copies[0].DataContext).HasProjectCopy);
            Assert.False(Assert.IsType<SidebarEntry>(copies[1].DataContext).HasProjectCopy);
            Assert.All(copies, AssertActionsHidden);
            foreach (var copy in copies)
            {
                Hover(window, PinRow(copy));
                AssertPin(window, copy, pinned: false);
            }
            Hover(window, PinRow(copies[0]));
            var outline = Assert.IsType<Path>(copies[0].Content);
            var geometry = outline.Data!.Bounds;
            var slot = InWindow(window, copies[0]).Width;
            var pin = copies[fromRecents ? 0 : 1];
            var hit = PinHit(pin);
            Assert.True(pin.Focus(NavigationMethod.Tab));
            Settle(window);
            Assert.Equal(Brush(window, "Gold"), hit.BorderBrush);
            Assert.Equal("Target", Named<TextBlock>(window, "SidebarRecapTitle").Text);
            Hover(window, pin);
            Assert.True(pin.IsPointerOver);
            Assert.Equal(Brush(window, "Strong"), Assert.IsType<Path>(pin.Content).Stroke);
            Assert.True(hit.Background is ISolidColorBrush { Color.A: 0 });

            ClickPinSlot(window, pin);
            Settle(window);
            window.MouseMove(outside);
            Settle(window);
            var filled = Assert.Single(TargetPins());
            AssertActionsHidden(filled);
            var pinnedTitle = Assert.IsType<TextBlock>(ChatButton(window, "Target").Content);
            var pinnedWidth = InWindow(window, pinnedTitle).Width;
            Hover(window, PinRow(filled));
            AssertPin(window, filled, pinned: true);
            Assert.Equal(pinnedWidth - InWindow(window, pinnedTitle).Width,
                Assert.IsType<Grid>(filled.Parent).Bounds.Width, 1);
            Assert.Equal(geometry, Assert.IsType<Path>(filled.Content).Data!.Bounds);
            Assert.Equal(slot, InWindow(window, filled).Width);
            AssertNoNavigation(pinned: true);

            ClickPinSlot(window, filled);
            Settle(window);
            window.MouseMove(outside);
            Settle(window);
            copies = TargetPins();
            Assert.Equal(2, copies.Length);
            Assert.All(copies, AssertActionsHidden);
            foreach (var b in copies)
            {
                Hover(window, PinRow(b));
                AssertPin(window, b, pinned: false);
                Assert.Equal(slot, InWindow(window, b).Width);
            }
            window.MouseMove(outside);
            Settle(window);
            AssertNoNavigation(pinned: false);
            Assert.Equal("Active", Named<TextBlock>(window, "SidebarRecapTitle").Text);
        }
        finally
        {
            window.Close();
            root.Delete(recursive: true);
        }
    }

    private static Border PinRow(Button button) =>
        button.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("chat-row"));

    private static void AssertActionsHidden(Button pin)
    {
        var strip = Assert.IsType<Grid>(pin.Parent);
        Assert.Equal(0, strip.Bounds.Width);
        Assert.Equal(0, strip.Opacity);
        Assert.False(strip.IsHitTestVisible);
    }

    private static void AssertPin(Window window, Button button, bool pinned)
    {
        Assert.True(button.IsEnabled && button.Focusable);
        Assert.Equal(1, Assert.IsType<Grid>(button.Parent).Opacity);
        Assert.Equal(pinned ? "Unpin chat" : "Pin chat", AutomationProperties.GetName(button));
        Assert.Equal(AutomationProperties.GetName(button), ToolTip.GetTip(button));
        var icon = Assert.IsType<Path>(button.Content);
        Assert.Equal(Brush(window, pinned ? "Gold" : "Pin"), icon.Stroke);
        if (pinned) Assert.Equal(Brush(window, "Gold"), icon.Fill);
        else Assert.Null(icon.Fill);
        var hit = PinHit(button);
        Assert.True(hit.Background is ISolidColorBrush { Color.A: 0 });
        Assert.True(hit.BorderBrush is ISolidColorBrush { Color.A: 0 });
    }

    private static Border PinHit(Button button) =>
        Assert.Single(button.GetVisualDescendants().OfType<Border>(), b => b.Name == "PART_PinHit");

    private static void ClickPinSlot(Window window, Button button)
    {
        // Hit the transparent edge of the slot, not the painted pushpin.
        var bounds = InWindow(window, button);
        var point = new Point(bounds.Left + 3, bounds.Center.Y);
        Assert.True(point.X < InWindow(window, Assert.IsType<Path>(button.Content)).Left);
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
    }

    private static IEnumerable<Button> RowPins(Window window) =>
        VisibleButtons(window).Where(b => b.Classes.Contains("pin"));

    private static IEnumerable<Border> SelectedRows(Window window) =>
        Named<Grid>(window, "ProjectsPane").GetVisualDescendants().OfType<Border>()
            .Where(b => b.Classes.Contains("chat-row") && b.Classes.Contains("selected") && b.IsEffectivelyVisible);

    private static IEnumerable<Button> VisibleButtons(Window window)
    {
        window.UpdateLayout();
        return Named<Grid>(window, "ProjectsPane").GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible);
    }

    private static Button ChatButton(Window window, string title) =>
        Assert.Single(VisibleButtons(window), b => b.Content is TextBlock text && text.Text == title);

    private static Button ActionsButton(Window window, string title) =>
        Assert.Single(ChatButton(window, title).GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("chat-row"))
            .GetVisualDescendants().OfType<Button>(), b => AutomationProperties.GetName(b) == "Chat actions");

    private static IBrush? Brush(Window window, string key) =>
        window.TryFindResource(key, window.ActualThemeVariant, out var value) ? value as IBrush : null;

    private static void Hover(Window window, Control control)
    {
        window.MouseMove(Center(window, control));
        window.UpdateLayout();
    }

    private static void Click(Window window, Control control)
    {
        var point = Center(window, control);
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        window.UpdateLayout();
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static Point Center(Window window, Control control)
    {
        var box = InWindow(window, control);
        Assert.True(box.Width > 0 && box.Height > 0, $"{control} must be arranged");
        return box.Center;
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
        public required string Lunie { get; init; }
        private DirectoryInfo? root;
        private Session? session;

        public static async Task<Fixture> StartAsync()
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var lunie = System.IO.Path.Combine(home, "git_repos", "lunie");
            var traffic = System.IO.Path.Combine(home, "git_repos", "traffic-lab");
            var activity = DateTimeOffset.UtcNow;
            List<ChatSummary> chats =
            [
                new("model", "Model + Animation", lunie, "Updated the animation timing.", activity),
                new("traffic", "Traffic Lab", traffic, LongRecap, activity),
                new("general", "General", traffic, "", activity),
                new("routing", "Motile Unit Routing", traffic, "Adjusted routes around obstacles.", activity),
                new("shadows", "Shadows + Lighting", traffic, "Checked shadows at low light.", activity),
                new("terrain", "Terrain", traffic, "Compared two height maps.", activity),
                new("camera", "Camera Controls", traffic, "Changed the zoom limits.", activity),
                new("path", "Pathfinding", traffic, "Reviewed the latest project changes.", activity)
            ];
            for (var i = 0; i < 24; i++) chats.Add(new($"extra-{i}", $"Extra chat {i}", traffic, $"Extra recap {i}."));
            var session = new Session(chats);
            var root = Directory.CreateTempSubdirectory("desktop-sidebar-recap-");
            var model = new WorkspaceViewModel();
            await model.LoadAsync(session, "fixture", CancellationToken.None);
            await model.ConfigureNavigationAsync("fixture", new ChatNavigation(System.IO.Path.Combine(root.FullName, "navigation.json")));
            model.ToggleProject(lunie); // Folders start folded; open both explicitly.
            model.ToggleProject(traffic);
            model.Selected = model.Chats.Single(c => c.Id == "traffic");
            await model.HistoryLoaded;
            var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
            model.Sidebar.First(e => e.Paging && e.PagingProject == traffic).ChangePage();
            window.Show();
            Settle(window);
            return new() { Window = window, Model = model, Lunie = lunie, root = root, session = session };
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
