using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;
using static Cercano.Desktop.WindowTests.SidebarRowHoverWindowTests;

namespace Cercano.Desktop.WindowTests;

/// <summary>
/// The active chat stays visible: an actual selection or resume through the model unfolds its
/// collapsed project and scrolls the row into view; hover and list refreshes never move the
/// list, and an explicit collapse or search afterwards wins. The active row keeps the orange
/// rail and bold title while another hovered row only gets a lighter fill and its row actions.
/// </summary>
public sealed class SidebarActiveChatWindowTests(ITestOutputHelper output)
{
    private static readonly string Gamma = System.IO.Path.Combine(Path.GetTempPath(), "sidebar-active", "gamma");

    [AvaloniaFact]
    public async Task SelectingAChatThroughTheModelRevealsItInACollapsedProject()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model) = (fixture.Window, fixture.Model);
        model.ToggleProject(Gamma);
        Settle(window);
        Probe(window, "collapsed, before select");
        Assert.Null(Find(window, "Gamma 7"));

        model.Selected = model.Chats.Single(c => c.Id == "g7");
        Settle(window);
        Probe(window, "after model select");
        AssertInView(window, "Gamma 7");
        Assert.Contains("selected", Row(window, "Gamma 7").Classes);
    }

    [AvaloniaFact]
    public async Task OpeningAChatRevealsItsProjectRowEvenWhenItAppearsInRecents()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model) = (fixture.Window, fixture.Model);
        Assert.Equal(0, List(window).Offset.Y);

        model.Sidebar.Single(e => e.Chat?.Id == "g7").Open();
        await model.HistoryLoaded;
        Settle(window);

        Assert.Equal(2, model.Sidebar.Count(e => e.Chat?.Id == "g7"));
        Assert.True(List(window).Offset.Y > 0); // The Recents copy is already near the top.
        AssertInView(window, "Gamma 7");
        Assert.Contains("selected", Row(window, "Gamma 7").Classes);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchingChatsFromSidebarLetsTypingContinueInTheDestinationDraft(bool keyboard)
    {
        await using var fixture = await Fixture.StartAsync(twoChats: true);
        var (window, model) = (fixture.Window, fixture.Model);
        var first = model.Selected;
        model.Draft = "first draft";
        model.Selected = model.Chats.Single(c => c.Id == "a2");
        model.Draft = "second draft";
        var destination = Assert.IsAssignableFrom<TextBox>(Named<ChatEditor>(window, "Composer").Child);
        destination.CaretIndex = 6;
        destination.SelectionStart = 0;
        destination.SelectionEnd = 6;
        model.Selected = first;
        Settle(window);

        var open = OpenButton(window, "Alpha 2");
        if (keyboard)
        {
            Assert.True(open.Focus(NavigationMethod.Tab));
            ActivateWithEnter(window);
        }
        else
        {
            Assert.True(Named<TextBox>(window, "ChatSearch").Focus());
            Click(window, open);
        }

        // Type without waiting for history or manually focusing the destination.
        var focused = window.FocusManager?.GetFocusedElement();
        var before = destination.Text;
        window.KeyTextInput("!");
        output.WriteLine($"{(keyboard ? "Enter" : "pointer")}: selected={model.Selected?.Id}; " +
            $"focused={focused?.GetType().Name ?? "<none>"}; destination={ReferenceEquals(focused, destination)}; " +
            $"text before='{before}', after='{destination.Text}', model='{model.Draft}'");
        Assert.Equal("a2", model.Selected?.Id);
        Assert.Equal("second draft", before);
        Assert.Same(destination, focused);
        Assert.Equal("second! draft", destination.Text);
        Assert.Equal(destination.Text, model.Draft);

        model.Selected = first;
        Assert.Equal("first draft", model.Draft);
        await model.HistoryLoaded;
    }

    [AvaloniaFact]
    public async Task ClickingTheSelectedSidebarChatReturnsTypingToItsDraft()
    {
        await using var fixture = await Fixture.StartAsync(twoChats: true);
        var (window, model) = (fixture.Window, fixture.Model);
        var selected = model.Selected;
        var history = model.HistoryLoaded;
        model.Draft = "retained draft";
        var field = Assert.IsAssignableFrom<TextBox>(Named<ChatEditor>(window, "Composer").Child);
        field.CaretIndex = 8;
        field.SelectionStart = 0;
        field.SelectionEnd = 8;

        Assert.True(Named<TextBox>(window, "ChatSearch").Focus());
        Click(window, OpenButton(window, "Alpha 1"));
        var focused = window.FocusManager?.GetFocusedElement();
        window.KeyTextInput("!");
        output.WriteLine($"Selected row re-click: focus={focused?.GetType().Name ?? "none"}; draft='{model.Draft}'");
        Assert.Same(selected, model.Selected);
        Assert.Same(history, model.HistoryLoaded);
        Assert.Same(field, focused);
        Assert.Equal("retained! draft", field.Text);
        Assert.Equal(field.Text, model.Draft);
    }

    [AvaloniaTheory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task SidebarOpenDoesNotFocusAnUnavailableDraft(bool readOnly, bool switching)
    {
        await using var fixture = await Fixture.StartAsync(twoChats: true);
        var (window, model) = (fixture.Window, fixture.Model);
        var first = model.Selected;
        model.Selected = model.Chats.Single(c => c.Id == "a2");
        model.Draft = "untouched";
        var field = Assert.IsAssignableFrom<TextBox>(Named<ChatEditor>(window, "Composer").Child);
        if (readOnly) model.CaptureUpdateDrafts();
        else field.IsEnabled = false;
        if (switching) model.Selected = first;
        Settle(window);
        Assert.True(Named<TextBox>(window, "ChatSearch").Focus());

        Click(window, OpenButton(window, "Alpha 2"));
        Assert.Equal("a2", model.Selected?.Id);
        if (readOnly) Assert.True(field.IsReadOnly);
        Assert.NotSame(field, window.FocusManager?.GetFocusedElement());
        window.KeyTextInput("!");
        Assert.Equal("untouched", model.Draft);
        await model.HistoryLoaded;
    }

    [AvaloniaFact]
    public async Task LateHistoryAndSidebarRefreshDoNotReclaimFocus()
    {
        var history = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await Fixture.StartAsync(twoChats: true, secondHistoryGate: history.Task);
        var (window, model) = (fixture.Window, fixture.Model);
        var search = Named<TextBox>(window, "ChatSearch");
        Task loading;
        try
        {
            Click(window, OpenButton(window, "Alpha 2"));
            loading = model.HistoryLoaded;
            Assert.Equal("a2", model.Selected?.Id);
            Assert.False(loading.IsCompleted);
            Assert.Same(Named<ChatEditor>(window, "Composer").Child, window.FocusManager?.GetFocusedElement());
            Assert.True(search.Focus());
        }
        finally { history.SetResult(); }

        await loading;
        Settle(window);
        Assert.Same(search, window.FocusManager?.GetFocusedElement());
        model.Query = "Alpha";
        Settle(window);
        Assert.Same(search, window.FocusManager?.GetFocusedElement());
    }

    [AvaloniaFact]
    public async Task SidebarDoesNotTakeFocusFromAnOwnedModalDialog()
    {
        await using var fixture = await Fixture.StartAsync(twoChats: true);
        var window = fixture.Window;
        var open = OpenButton(window, "Alpha 2");
        var field = new TextBox();
        var dialog = new Window { Content = field };
        var closed = dialog.ShowDialog(window);
        try
        {
            Settle(dialog);
            Assert.True(field.Focus());
            // Headless pointer injection bypasses native owner input blocking. Exercise
            // the routed activation guard without moving focus on pointer-down.
            open.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("a1", fixture.Model.Selected?.Id);
            Assert.False(Named<ChatEditor>(window, "Composer").IsKeyboardFocusWithin);
            Assert.Same(field, dialog.FocusManager?.GetFocusedElement());
            dialog.KeyTextInput("dialog text");
            Assert.Equal("dialog text", field.Text);
        }
        finally { dialog.Close(); }
        await closed;
    }

    private static Button OpenButton(Window window, string title) =>
        Title(window, title).GetVisualAncestors().OfType<Button>().First();

    private static void Click(Window window, Button button)
    {
        var point = InWindow(window, button).Center;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
    }

    private static void ActivateWithEnter(Window window)
    {
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
    }

    [AvaloniaFact]
    public async Task BothSidebarCopiesShowSelectedStylingWhenSwitchingChats()
    {
        await using var fixture = await Fixture.StartAsync(twoChats: true);
        var (window, model) = (fixture.Window, fixture.Model);
        await Open("a2", recents: false);
        await Open("a1", recents: false);
        AssertSelection("a1");

        await Open("a2", recents: true);
        AssertSelection("a2");

        async Task Open(string id, bool recents)
        {
            var row = Assert.Single(Rows(), r => r.DataContext is SidebarEntry e && e.Chat?.Id == id && e.HasProjectCopy == recents);
            var button = Assert.Single(row.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("chat-open"));
            var point = InWindow(window, button).Center;
            window.MouseDown(point, Avalonia.Input.MouseButton.Left);
            window.MouseUp(point, Avalonia.Input.MouseButton.Left);
            await model.HistoryLoaded;
            Settle(window);
            Park(window);
            Assert.Equal(id, model.Selected?.Id);
        }

        void AssertSelection(string id)
        {
            var rows = Rows().ToArray();
            Assert.Equal(4, rows.Length);
            foreach (var row in rows)
            {
                var entry = Assert.IsType<SidebarEntry>(row.DataContext);
                output.WriteLine($"{entry.Label}/{(entry.HasProjectCopy ? "Recents" : "folder")}: Selected={entry.Selected}, " +
                    $"HasProjectCopy={entry.HasProjectCopy}, classes={string.Join(",", row.Classes)}, fill={row.Background}, rail={Rail(row).IsEffectivelyVisible}");
            }
            foreach (var row in rows)
            {
                var active = ((SidebarEntry)row.DataContext!).Chat?.Id == id;
                Assert.Equal(active, row.Classes.Contains("selected"));
                Assert.Equal(active, Rail(row).IsEffectivelyVisible);
                if (active) Assert.Equal(Color(window, "SidebarSelected"), SolidColor(row.Background));
            }
        }

        IEnumerable<Border> Rows() => Named<ListBox>(window, "ChatList").GetVisualDescendants().OfType<Border>()
            .Where(r => r.Classes.Contains("chat-row") && r.IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public async Task PagingButtonsAcceptKeyboardActivationWithoutSelectingOrJumpingToTheTop()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model) = (fixture.Window, fixture.Model);
        var list = Named<ListBox>(window, "ChatList");
        var scroll = List(window);
        Button Pager(bool fewer)
        {
            var entry = model.Sidebar.Single(e => e.PagingProject == Gamma && e.Paging && e.ShowFewer == fewer);
            list.ScrollIntoView(list.Items.IndexOf(entry));
            Settle(window);
            return Assert.Single(list.GetVisualDescendants().OfType<Button>(), b =>
                b.IsEffectivelyVisible && b.Classes.Contains("sidebar-page") && Equals(b.DataContext, entry));
        }
        void Activate(Button button)
        {
            Assert.True(button.Focus(Avalonia.Input.NavigationMethod.Tab));
            Settle(window);
            window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Enter, Avalonia.Input.RawInputModifiers.None);
            window.KeyReleaseQwerty(Avalonia.Input.PhysicalKey.Enter, Avalonia.Input.RawInputModifiers.None);
            Settle(window);
        }

        var more = Pager(fewer: false);
        Assert.Equal($"Show 2 more · 2 hidden in {Gamma}", Avalonia.Automation.AutomationProperties.GetName(more));
        var offset = scroll.Offset.Y;
        Assert.True(offset > 0);
        Activate(more);
        Assert.Contains(model.Sidebar, e => e.Chat?.Id == "g12");
        Assert.InRange(scroll.Offset.Y, offset - 1, offset + 32);
        Assert.True(list.IsKeyboardFocusWithin);
        Assert.Equal("a1", model.Selected?.Id);
        Assert.Single(model.Sidebar, e => e.Selected);

        Activate(Pager(fewer: true));
        Assert.DoesNotContain(model.Sidebar, e => e.Chat?.Id == "g12");
        Assert.True(scroll.Offset.Y > 0);
        Assert.True(list.IsKeyboardFocusWithin);
        Assert.Equal("a1", model.Selected?.Id);
        Assert.Single(model.Sidebar, e => e.Selected);
    }

    [AvaloniaFact]
    public async Task ResumingAChatThroughTheModelRevealsItAgainAfterAnExplicitCollapse()
    {
        await using var fixture = await Fixture.StartAsync(resumable: true);
        var (window, model) = (fixture.Window, fixture.Model);
        model.Selected = model.Chats.Single(c => c.Id == "g7");
        await model.HistoryLoaded;
        Settle(window);
        // The user folds the project and scrolls back to the top before resuming.
        model.ToggleProject(Gamma);
        List(window).Offset = default;
        Settle(window);
        Assert.Null(Find(window, "Gamma 7"));

        await Until(window, () => model.CanResumeChat);
        await model.ResumeChat();
        await model.HistoryLoaded;
        Settle(window);
        Probe(window, "after resume");
        Assert.Equal(["g7"], fixture.Resumes);
        Assert.Equal("g7", model.Selected?.Id);
        AssertInView(window, "Gamma 7");
    }

    [AvaloniaFact]
    public async Task HoverAndRefreshNeverMoveTheListAndExplicitCollapseOrSearchWins()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model) = (fixture.Window, fixture.Model);
        model.ToggleProject(Gamma);
        model.Selected = model.Chats.Single(c => c.Id == "g7");
        Settle(window);
        AssertInView(window, "Gamma 7");
        var offset = List(window).Offset;

        // Real pointer hover on another visible row and a sidebar refresh keep the offset.
        window.MouseMove(InWindow(window, Title(window, "Gamma 2")).Center);
        Settle(window);
        Assert.Equal(offset, List(window).Offset);
        model.Query = "";
        Settle(window);
        Assert.Equal(offset, List(window).Offset);
        Park(window);
        Assert.Equal(offset, List(window).Offset);

        // Explicit collapse after selection stays collapsed through refreshes.
        model.ToggleProject(Gamma);
        Settle(window);
        model.Query = "";
        Settle(window);
        Assert.Null(Find(window, "Gamma 7"));
        Assert.Equal("g7", model.Selected?.Id);

        // A search is not cleared or overridden by the active chat.
        model.ToggleProject(Gamma);
        model.Query = "Alpha";
        Settle(window);
        Assert.Equal("Alpha", model.Query);
        Assert.Null(Find(window, "Gamma 7"));
    }

    [AvaloniaFact]
    public async Task HoveredRowGetsALighterFillAndMenuWhileTheActiveRowKeepsTheRail()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model) = (fixture.Window, fixture.Model);
        model.Selected = model.Chats.Single(c => c.Id == "a1");
        Settle(window);
        Park(window);
        window.MouseMove(InWindow(window, Title(window, "Alpha 2")).Center);
        Settle(window);
        Probe(window, "hover Alpha 2 with Alpha 1 active");

        var active = Row(window, "Alpha 1");
        var hovered = Row(window, "Alpha 2");
        Assert.Equal(Color(window, "SidebarSelected"), SolidColor(active.Background));
        Assert.True(Rail(active).IsEffectivelyVisible, "active rail");
        Assert.Equal(Color(window, "Orange"), SolidColor(Rail(active).Background));
        Assert.True(Title(window, "Alpha 1").FontWeight >= FontWeight.SemiBold);
        Assert.Equal(Color(window, "Strong"), SolidColor(Title(window, "Alpha 1").Foreground));

        var fill = SolidColor(hovered.Background);
        Assert.NotEqual(0, fill.A);
        Assert.NotEqual(Color(window, "SidebarSelected"), fill);
        Assert.True(Distance(fill, Color(window, "Sidebar")) < Distance(Color(window, "SidebarSelected"), Color(window, "Sidebar")),
            $"hover fill {fill} must be lighter than the selected fill");
        Assert.False(Rail(hovered).IsEffectivelyVisible, "hovered rail");
        Assert.True(Title(window, "Alpha 2").FontWeight <= FontWeight.Normal);
        Assert.Equal(1, Actions(window, "Alpha 2").Opacity);
        Assert.Equal(1, Actions(window, "Alpha 1").Opacity);

        // Only the active row carries a bar; the list never paints its own selection.
        var rails = Named<Grid>(window, "ProjectsPane").GetVisualDescendants().OfType<Border>()
            .Where(b => b.Classes.Contains("chat-rail") && b.IsEffectivelyVisible).ToArray();
        Assert.Same(Rail(active), Assert.Single(rails));
        foreach (var item in List(window).GetVisualDescendants().OfType<ListBoxItem>())
            Assert.True(item.Background is null || SolidColor(item.Background).A == 0, $"item bg {item.Background}");

        // Recap preview still follows the hover, without selecting.
        Assert.Equal("Alpha 2", Named<TextBlock>(window, "SidebarRecapTitle").Text);
        Assert.Equal("a1", model.Selected?.Id);
    }

    private void Probe(Window window, string phase)
    {
        var list = List(window);
        output.WriteLine($"== {phase}: offset={list.Offset} viewport={list.Viewport} extent={list.Extent}");
        foreach (var name in new[] { "Alpha 1", "Alpha 2", "Gamma 7" })
        {
            if (Find(window, name) is not { } title) { output.WriteLine($"[{name}] absent"); continue; }
            var row = Row(window, name);
            var top = row.TranslatePoint(default, list);
            output.WriteLine($"[{name}] classes={string.Join(",", row.Classes)} bg={row.Background} rail={Rail(row).IsEffectivelyVisible} " +
                $"weight={title.FontWeight} actions={Actions(window, name).Opacity} top={top}");
        }
    }

    private static TextBlock? Find(Window window, string title) =>
        Named<Grid>(window, "ProjectsPane").GetVisualDescendants().OfType<TextBlock>()
            .SingleOrDefault(t => t.Classes.Contains("chat-title") && t.Text == title && t.IsEffectivelyVisible);

    private static ScrollViewer List(Window window) =>
        Named<Grid>(window, "ProjectsPane").GetVisualDescendants().OfType<ListBox>().First()
            .GetVisualDescendants().OfType<ScrollViewer>().First();

    private static void AssertInView(Window window, string name)
    {
        Assert.NotNull(Find(window, name));
        var list = List(window);
        var row = Row(window, name);
        var top = row.TranslatePoint(default, list);
        Assert.True(top.HasValue);
        Assert.True(top.Value.Y >= -0.5 && top.Value.Y + row.Bounds.Height <= list.Viewport.Height + 0.5,
            $"{name} at {top} outside viewport {list.Viewport}");
    }

    private static double Distance(Color a, Color b) =>
        Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);

    private static Color SolidColor(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private static Color Color(Window window, string key) =>
        window.TryFindResource(key, window.ActualThemeVariant, out var value) && value is ISolidColorBrush b
            ? b.Color : throw new Xunit.Sdk.XunitException($"missing brush {key}");

    private static async Task Until(Window window, Func<bool> done)
    {
        for (var i = 0; i < 150 && !done(); i++)
        {
            Settle(window);
            await Task.Delay(20);
        }
        Settle(window);
        Assert.True(done());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required MainWindow Window { get; init; }
        public required WorkspaceViewModel Model { get; init; }
        public IReadOnlyList<string> Resumes => track ?? [];
        private DirectoryInfo? root;

        public static async Task<Fixture> StartAsync(bool resumable = false, bool twoChats = false, Task? secondHistoryGate = null)
        {
            var parent = System.IO.Path.GetDirectoryName(Gamma)!;
            var activity = DateTimeOffset.UtcNow;
            List<ChatSummary> chats = [];
            foreach (var (project, label) in new[] { ("alpha", "Alpha"), ("beta", "Beta"), ("gamma", "Gamma") })
                for (var i = 1; i <= 12; i++)
                    chats.Add(new($"{label[0]}{i}".ToLowerInvariant(), $"{label} {i}", System.IO.Path.Combine(parent, project), $"Recap {label} {i}.", i == 12 ? activity.AddDays(-45) : activity));
            var root = Directory.CreateTempSubdirectory("desktop-sidebar-active-");
            var model = new WorkspaceViewModel();
            var resumes = new List<string>();
            if (resumable)
            {
                Set(model, "AdoptChat", new Action<IAgentSession>(_ => { }));
                Set(model, "ResumeOwner", new Func<string, CancellationToken, Task<IAgentSession>>((id, _) =>
                {
                    resumes.Add(id);
                    return Task.FromResult<IAgentSession>(new Session(chats, id));
                }));
            }
            await model.LoadAsync(new Session(twoChats ? chats.Take(2).ToArray() : chats, resumable ? "mine" : null, secondHistoryGate),
                "fixture", CancellationToken.None);
            await model.ConfigureNavigationAsync("fixture", new ChatNavigation(System.IO.Path.Combine(root.FullName, "navigation.json")));
            // Folders start folded; these scenarios explicitly open every project first.
            foreach (var project in new[] { "alpha", "beta", "gamma" }.Select(p => System.IO.Path.Combine(parent, p)))
                if (model.Sidebar.Any(e => e.ProjectKey == project)) model.ToggleProject(project);
            Assert.DoesNotContain(model.Sidebar, e => e.ProjectHeader && e.Collapsed);
            model.Selected = model.Chats.Single(c => c.Id == "a1");
            await model.HistoryLoaded;
            var window = new MainWindow { DataContext = model, Width = 1440, Height = 700 };
            Palette.Apply(window, Palette.Names[0]);
            window.Show();
            Settle(window);
            var fixture = new Fixture { Window = window, Model = model, root = root };
            fixture.track = resumes;
            return fixture;
        }

        private List<string>? track;

        private static void Set(WorkspaceViewModel vm, string name, object value) =>
            typeof(WorkspaceViewModel).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, value);

        public ValueTask DisposeAsync()
        {
            Window.Close();
            root?.Delete(recursive: true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Session(IReadOnlyList<ChatSummary> chats, string? pin, Task? secondHistoryGate = null) : IAgentSession, ITurnSession
    {
        public string? PinnedConversation => pin;
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult(chats);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            if (id == "a2" && secondHistoryGate is not null) await secondHistoryGate.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            yield return new(false, [new() { Id = $"{id}-turn", Role = "assistant", Content = $"History for {id}" }]);
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
