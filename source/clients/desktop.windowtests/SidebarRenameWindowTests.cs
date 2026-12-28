using System.Runtime.CompilerServices;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

/// <summary>The sidebar … → Rename… dialog on a row that is not the selected chat. Synthetic fixtures only.</summary>
public sealed class SidebarRenameWindowTests
{
    private const string SelfHost = "CERCANO - AVALONIA SELF HOST";

    [AvaloniaFact]
    public async Task UnselectedRowRenameSavesUpdatesEveryCopyAndSurvivesReload()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model, session) = (fixture.Window, fixture.Model, fixture.Session);
        var selected = model.Selected;
        var transcript = model.Transcript;

        var dialog = OpenRename(window, SelfHost);
        var box = Box(dialog);
        Assert.Equal(SelfHost, box.Text);
        Assert.False(Save(dialog).IsEnabled);
        box.Text = "  Renamed Self Host  ";
        Settle(window);
        Assert.True(Save(dialog).IsEnabled);
        Save(dialog).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Drain(window);

        Assert.Equal(["self=Renamed Self Host"], session.Requests);
        Assert.Equal("Renamed Self Host", model.Chats.Single(c => c.Id == "self").Title);
        Assert.Equal(["Synthetic Selected", "Renamed Self Host", "Synthetic Other"], VisibleRows(window));
        // Selection, its title, recap pane, draft and transcript are untouched; unrelated titles too.
        Assert.Same(selected, model.Selected);
        Assert.Same(transcript, model.Transcript);
        Assert.Equal("Synthetic Selected", model.Title);
        Assert.Equal("Synthetic Selected", Named<TextBlock>(window, "SidebarRecapTitle").Text);
        Assert.Equal("selected draft", model.Draft);
        Assert.Equal("Synthetic Other", model.Chats.Single(c => c.Id == "other").Title);
        // The previewed recap pane shows the new title for the renamed chat.
        model.HoverSidebarChat(model.Chats.Single(c => c.Id == "self"));
        Settle(window);
        Assert.Equal("Renamed Self Host", Named<TextBlock>(window, "SidebarRecapTitle").Text);
        model.EndSidebarHover(model.Chats.Single(c => c.Id == "self"));

        await model.LoadAsync(session, "fixture", default);
        Settle(window);
        Assert.Equal(["Synthetic Selected", "Renamed Self Host", "Synthetic Other"], VisibleRows(window));
        Assert.Equal("Synthetic Selected", model.Title);
    }

    [AvaloniaFact]
    public async Task SelectedRowRenameRefreshesHeaderAndRecapTitle()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model) = (fixture.Window, fixture.Model);
        var dialog = OpenRename(window, "Synthetic Selected");
        Box(dialog).Text = "Selected Renamed";
        Settle(window);
        Save(dialog).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Drain(window);
        Assert.Equal("Selected Renamed", model.Title);
        Assert.Equal("Selected Renamed", Named<TextBlock>(window, "SidebarRecapTitle").Text);
        Assert.Contains("Selected Renamed", VisibleRows(window));
        Assert.Equal("selected draft", model.Draft);
    }

    [AvaloniaFact]
    public async Task OpenDialogFollowsATitleChangedUnderneathAndComparesWithTheLiveTitle()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model, session) = (fixture.Window, fixture.Model, fixture.Session);
        var dialog = OpenRename(window, "Synthetic Other");
        var box = Box(dialog);

        Assert.True(await model.RenameAsync(model.Chats.Single(c => c.Id == "other"), "Changed Elsewhere"));
        Settle(window);
        // Untouched text follows the live title, and saving it again is pointless.
        Assert.Equal("Changed Elsewhere", box.Text);
        Assert.False(Save(dialog).IsEnabled);
        // Restoring the old title is now a real change.
        box.Text = "Synthetic Other";
        Settle(window);
        Assert.True(Save(dialog).IsEnabled);
        // Typed text is never overwritten by a later change.
        Assert.True(await model.RenameAsync(model.Chats.Single(c => c.Id == "other"), "Third"));
        Settle(window);
        Assert.Equal("Synthetic Other", box.Text);
        Save(dialog).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Drain(window);
        Assert.Equal("Synthetic Other", model.Chats.Single(c => c.Id == "other").Title);
        Assert.Equal("other=Synthetic Other", session.Requests[^1]);
    }

    [AvaloniaFact]
    public async Task DialogForAChatThatLeavesTheListCannotSaveSilently()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model, session) = (fixture.Window, fixture.Model, fixture.Session);
        var dialog = OpenRename(window, "Synthetic Other");
        Box(dialog).Text = "Too late";
        Settle(window);
        Assert.True(Save(dialog).IsEnabled);
        session.Remove("other");
        await model.LoadAsync(session, "fixture", default);
        Settle(window);
        Assert.False(Save(dialog).IsEnabled);
        dialog.Close();
        await Drain(window);
        Assert.Empty(session.Requests);
    }

    private static Window OpenRename(Window window, string title)
    {
        var actions = ActionsButton(window, title);
        var flyout = Assert.IsType<MenuFlyout>(actions.Flyout);
        flyout.ShowAt(actions);
        Settle(window);
        flyout.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Rename…")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        flyout.Hide();
        Settle(window);
        var dialog = Assert.Single(window.OwnedWindows);
        Assert.Equal("Rename chat", dialog.Title);
        return dialog;
    }

    private static TextBox Box(Window dialog) => dialog.GetVisualDescendants().OfType<TextBox>().Single();

    private static Button Save(Window dialog) =>
        dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Rename"));

    private static string[] VisibleRows(Window window)
    {
        window.UpdateLayout();
        return window.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.Classes.Contains("chat-title") && t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToArray();
    }

    private static async Task Drain(Window window)
    {
        for (var i = 0; i < 10; i++) { Settle(window); await Task.Yield(); }
    }

    private static void Settle(Window window) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }

    private static T Named<T>(Window window, string name) where T : Control =>
        Assert.IsAssignableFrom<T>(window.FindControl<T>(name));

    private static Button ActionsButton(Window window, string title)
    {
        window.UpdateLayout();
        var row = window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Content is TextBlock t && t.Text == title);
        return row.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("chat-row"))
            .GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Chat actions");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required MainWindow Window { get; init; }
        public required WorkspaceViewModel Model { get; init; }
        public required Session Session { get; init; }

        public static async Task<Fixture> StartAsync()
        {
            var session = new Session();
            var model = new WorkspaceViewModel();
            await model.LoadAsync(session, "fixture", default);
            model.Selected = model.Chats.Single(c => c.Id == "sel");
            await model.HistoryLoaded;
            model.Draft = "selected draft";
            var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
            window.Show();
            Settle(window);
            return new() { Window = window, Model = model, Session = session };
        }

        public ValueTask DisposeAsync()
        {
            foreach (var owned in Window.OwnedWindows.ToArray()) owned.Close();
            Window.Close();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Session : IAgentSession, IChatRenameSession
    {
        private readonly DateTimeOffset activity = DateTimeOffset.UtcNow;
        private readonly List<(string Id, string Title)> titles =
            [("sel", "Synthetic Selected"), ("self", SelfHost), ("other", "Synthetic Other")];
        public List<string> Requests { get; } = [];
        public void Remove(string id) => titles.RemoveAll(t => t.Id == id);

        public Task<bool> RenameAsync(string id, string title, CancellationToken token)
        {
            Requests.Add($"{id}={title}");
            var index = titles.FindIndex(t => t.Id == id);
            if (index < 0) return Task.FromResult(false);
            titles[index] = (id, title);
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(titles
                .Select(t => new ChatSummary(t.Id, t.Title, "/synthetic/project", $"Synthetic recap {t.Id}", activity)).ToArray());

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
