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
/// Hover under a real pointer: the hovered row gets a lighter fill and its row actions while the active
/// row keeps the orange rail, charcoal fill and bold title, so only the active row is highlighted.
/// The recap preview follows the hover. Nothing navigates, moves or takes focus.
/// </summary>
public sealed class SidebarRowHoverWindowTests(ITestOutputHelper output)
{
    private const string Selected = "Traffic Lab";
    private const string Inactive = "General";

    [AvaloniaFact]
    public async Task HoveringAnUnselectedRowGivesItTheOnlyHighlightWithoutSideEffects()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model) = (fixture.Window, fixture.Model);
        Park(window);
        Assert.True(Named<TextBox>(window, "ChatSearch").Focus(NavigationMethod.Tab));
        Settle(window);
        var focused = window.FocusManager?.GetFocusedElement();
        var selected = model.Selected;
        var transcript = model.Transcript;
        var boxes = new[] { Selected, Inactive, "Terrain" }.Select(n => InWindow(window, Row(window, n))).ToArray();
        var titleBox = InWindow(window, Title(window, Inactive));
        var changes = new List<string?>();
        model.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        Dump(window, "rest");

        window.MouseMove(InWindow(window, Title(window, Inactive)).Center);
        Settle(window);
        Dump(window, "hover General");
        AssertHovered(window, Inactive);
        AssertHighlighted(window, Selected);
        AssertPlain(window, "Terrain");
        Assert.Single(Highlighted(window));
        Assert.Equal(Inactive, Named<TextBlock>(window, "SidebarRecapTitle").Text);

        // Hover is not selection, navigation, layout or focus.
        Assert.Same(selected, model.Selected);
        Assert.Same(transcript, model.Transcript);
        Assert.DoesNotContain("selected", Row(window, Inactive).Classes);
        Assert.Contains("selected", Row(window, Selected).Classes);
        Assert.DoesNotContain(nameof(model.Sidebar), changes);
        Assert.DoesNotContain(nameof(model.Selected), changes);
        Assert.Equal(boxes, new[] { Selected, Inactive, "Terrain" }.Select(n => InWindow(window, Row(window, n))).ToArray());
        Assert.Equal(titleBox.Position, InWindow(window, Title(window, Inactive)).Position);
        Assert.Same(focused, window.FocusManager?.GetFocusedElement());

        // Moving straight to another row hands over the hover and recap; the active row stays.
        window.MouseMove(InWindow(window, Title(window, "Terrain")).Center);
        Settle(window);
        AssertHovered(window, "Terrain");
        AssertPlain(window, Inactive);
        AssertHighlighted(window, Selected);
        Assert.Single(Highlighted(window));
        Assert.Equal("Terrain", Named<TextBlock>(window, "SidebarRecapTitle").Text);

        // Hovering the selected row itself keeps it the single highlight.
        window.MouseMove(InWindow(window, Title(window, Selected)).Center);
        Settle(window);
        AssertHighlighted(window, Selected);
        Assert.Single(Highlighted(window));
    }

    [AvaloniaFact]
    public async Task MovingAcrossTheRowActionsKeepsTheHoverAndPinDoesNotSelect()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model) = (fixture.Window, fixture.Model);
        Park(window);
        var archive = Actions(window, Inactive);
        var title = InWindow(window, Title(window, Inactive));
        window.MouseMove(title.Center);
        Settle(window);
        var button = InWindow(window, archive);

        // Sweep from the title over the pin and archive buttons; the row never loses the highlight.
        for (var x = title.Left; x <= button.Right - 1; x += 6)
        {
            window.MouseMove(new Point(x, button.Center.Y));
            Settle(window);
            AssertHovered(window, Inactive);
            AssertHighlighted(window, Selected);
            Assert.Equal(Inactive, Named<TextBlock>(window, "SidebarRecapTitle").Text);
        }

        // Rows have no … menu; a real click on the pin acts without selecting the chat.
        Assert.DoesNotContain(Row(window, Inactive).GetVisualDescendants().OfType<Button>(), b => b.Flyout != null);
        var pin = InWindow(window, Assert.Single(Row(window, Inactive).GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("pin")));
        window.MouseMove(pin.Center);
        window.MouseDown(pin.Center, MouseButton.Left);
        window.MouseUp(pin.Center, MouseButton.Left);
        Settle(window);
        Assert.Contains(model.Sidebar, e => e.Pinned && e.Chat?.Title == Inactive);
        Assert.False(Named<ChatEditor>(window, "Composer").IsKeyboardFocusWithin);
        Assert.Equal(Selected, model.Selected?.Title);
        Assert.Contains("selected", Row(window, Selected).Classes);
    }

    [AvaloniaFact]
    public async Task ExitingTheListRestoresTheSelectedRowAndKeyboardFocusStillReveals()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model) = (fixture.Window, fixture.Model);
        Park(window);
        window.MouseMove(InWindow(window, Title(window, Inactive)).Center);
        Settle(window);
        AssertHovered(window, Inactive);
        AssertHighlighted(window, Selected);

        Park(window);
        Dump(window, "exit");
        AssertHighlighted(window, Selected);
        AssertPlain(window, Inactive);
        Assert.Equal(0, ActionOpacity(window, Inactive));
        Assert.Single(Highlighted(window));
        Assert.Equal(Selected, Named<TextBlock>(window, "SidebarRecapTitle").Text);
        Assert.False(model.SidebarHovering);

        // Keyboard focus reveals the row actions without moving the highlight or selecting.
        var open = Title(window, Inactive).GetVisualAncestors().OfType<Button>().First();
        Assert.True(open.Focus(NavigationMethod.Tab));
        Settle(window);
        Assert.Equal(1, ActionOpacity(window, Inactive));
        AssertHighlighted(window, Selected);
        Assert.Equal(Selected, model.Selected?.Title);
    }

    private static IEnumerable<Border> Highlighted(Window window) =>
        Named<Grid>(window, "ProjectsPane").GetVisualDescendants().OfType<Border>()
            .Where(b => b.Classes.Contains("chat-row") && b.IsEffectivelyVisible && Rail(b).IsVisible);

    private static void AssertHighlighted(Window window, string name)
    {
        var row = Row(window, name);
        var title = Title(window, name);
        Assert.Equal(Color(window, "SidebarSelected"), SolidColor(row.Background));
        Assert.True(Rail(row).IsEffectivelyVisible, $"{name} rail");
        Assert.Equal(Color(window, "Orange"), SolidColor(Rail(row).Background));
        Assert.True(title.FontWeight >= FontWeight.SemiBold, $"{name} weight {title.FontWeight}");
        Assert.Equal(Color(window, "Strong"), SolidColor(title.Foreground));
        Assert.Equal(row.IsPointerOver ? 1 : 0, ActionOpacity(window, name));
    }

    private static void AssertHovered(Window window, string name)
    {
        var row = Row(window, name);
        var title = Title(window, name);
        Assert.Equal(Color(window, "SidebarHover"), SolidColor(row.Background));
        Assert.False(Rail(row).IsEffectivelyVisible, $"{name} rail");
        Assert.True(title.FontWeight <= FontWeight.Normal, $"{name} weight {title.FontWeight}");
        Assert.Equal(1, ActionOpacity(window, name));
    }

    private static void AssertPlain(Window window, string name)
    {
        var row = Row(window, name);
        var title = Title(window, name);
        Assert.True(row.Background is null || SolidColor(row.Background).A == 0, $"{name} bg {row.Background}");
        Assert.False(Rail(row).IsEffectivelyVisible, $"{name} rail");
        Assert.True(title.FontWeight <= FontWeight.Normal, $"{name} weight {title.FontWeight}");
        Assert.Equal(Color(window, "Chat"), SolidColor(title.Foreground));
        Assert.Equal(0, ActionOpacity(window, name));
    }

    private static Color SolidColor(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private static Color Color(Window window, string key) =>
        window.TryFindResource(key, window.ActualThemeVariant, out var value) && value is ISolidColorBrush b
            ? b.Color : throw new Xunit.Sdk.XunitException($"missing brush {key}");

    private void Dump(Window window, string phase)
    {
        output.WriteLine($"== {phase}");
        foreach (var name in new[] { Selected, Inactive })
        {
            var row = Row(window, name);
            var title = Title(window, name);
            output.WriteLine($"[{name}] classes={string.Join(",", row.Classes)} pointerover={row.IsPointerOver} bg={row.Background} " +
                $"weight={title.FontWeight} fg={title.Foreground} rail={Rail(row).IsVisible} actions={ActionOpacity(window, name)}");
        }
        output.WriteLine($"recap={Named<TextBlock>(window, "SidebarRecapTitle").Text}");
    }

    internal static void Park(Window window)
    {
        window.MouseMove(new Point(InWindow(window, Named<Grid>(window, "ProjectsPane")).Right + 400, 400));
        Settle(window);
    }

    internal static TextBlock Title(Window window, string title) =>
        Assert.Single(Named<Grid>(window, "ProjectsPane").GetVisualDescendants().OfType<TextBlock>(),
            t => t.Classes.Contains("chat-title") && t.Text == title && t.IsEffectivelyVisible);

    internal static Border Row(Window window, string title) =>
        Title(window, title).GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("chat-row"));

    internal static Border Rail(Border row) =>
        Assert.Single(row.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("chat-rail"));

    // The trailing row action; it sits in the same strip as the pin.
    internal static Button Actions(Window window, string title) =>
        Assert.Single(Row(window, title).GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("chat-archive"));

    private static double ActionOpacity(Window window, string title) =>
        Assert.IsType<Grid>(Actions(window, title).Parent).Opacity;

    internal static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    internal static Rect InWindow(Window window, Control control)
    {
        var origin = control.TranslatePoint(default, window);
        Assert.True(origin.HasValue, $"{control} must be attached");
        return new Rect(origin.Value, control.Bounds.Size);
    }

    internal static T Named<T>(Window window, string name) where T : Control =>
        Assert.IsAssignableFrom<T>(window.FindControl<T>(name));

    private sealed class Fixture : IAsyncDisposable
    {
        public required MainWindow Window { get; init; }
        public required WorkspaceViewModel Model { get; init; }
        private DirectoryInfo? root;

        public static async Task<Fixture> StartAsync()
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var traffic = System.IO.Path.Combine(home, "git_repos", "traffic-lab");
            var activity = DateTimeOffset.UtcNow;
            List<ChatSummary> chats =
            [
                new("traffic", Selected, traffic, "Collision checks started.", activity),
                new("general", Inactive, traffic, "", activity),
                new("routing", "Motile Unit Routing", traffic, "Adjusted routes around obstacles.", activity),
                new("terrain", "Terrain", traffic, "Compared two height maps.", activity)
            ];
            var root = Directory.CreateTempSubdirectory("desktop-sidebar-hover-");
            var model = new WorkspaceViewModel();
            await model.LoadAsync(new Session(chats), "fixture", CancellationToken.None);
            await model.ConfigureNavigationAsync("fixture", new ChatNavigation(System.IO.Path.Combine(root.FullName, "navigation.json")));
            model.Selected = model.Chats.Single(c => c.Id == "traffic");
            await model.HistoryLoaded;
            var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
            Palette.Apply(window, Palette.Names[0]);
            window.Show();
            Settle(window);
            return new() { Window = window, Model = model, root = root };
        }

        public ValueTask DisposeAsync()
        {
            Window.Close();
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
