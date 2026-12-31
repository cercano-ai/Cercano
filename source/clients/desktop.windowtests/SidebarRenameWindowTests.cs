using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using System.Runtime.CompilerServices;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

/// <summary>Exercises the sidebar rename dialog with synthetic sessions.</summary>
public sealed class SidebarRenameWindowTests(ITestOutputHelper output)
{
    private const string SelfHost = "CERCANO - AVALONIA SELF HOST";

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicateRowRenameSurvivesBackgroundRefresh(bool recents)
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model, session) = (fixture.Window, fixture.Model, fixture.Session);
        Assert.Equal(2, VisibleRows(window).Count(t => t == SelfHost));

        // Double-click rename opens the chat first; the rename must not disturb it afterwards.
        var dialog = OpenRename(window, SelfHost, recents);
        await model.HistoryLoaded;
        Assert.Equal("self", model.Selected?.Id);
        var selected = model.Selected;
        var transcript = model.Transcript;
        var history = model.HistoryLoaded;
        var box = Box(dialog);
        Assert.Equal(SelfHost, box.Text);
        Assert.False(Save(dialog).IsEnabled);
        const string refreshed = "A longer title returned by the background refresh";
        session.SetTitle("self", refreshed);
        await model.RefreshMetadataAsync();
        Settle(dialog);
        Assert.Equal(refreshed, box.Text);
        Assert.False(Save(dialog).IsEnabled);
        output.WriteLine($"Refreshed dialog: text={box.Text}; selected={box.SelectedText}; focused={box.IsFocused}; enabled={Save(dialog).IsEnabled}");
        dialog.KeyTextInput("  Renamed Self Host  ");
        Settle(dialog);
        session.SetTitle("self", "Newer remote title");
        await model.RefreshMetadataAsync();
        Settle(dialog);
        Assert.True(Save(dialog).IsEnabled);

        session.RenameGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = false;
        dialog.Closed += (_, _) => closed = true;
        Click(Save(dialog));
        await Drain(window);
        output.WriteLine($"Save: requests={string.Join(", ", session.Requests)}; selected={model.Selected?.Id}; draft={model.Draft}; closed={closed}; visible={dialog.IsVisible}; owned={window.OwnedWindows.Contains(dialog)}");
        Assert.Equal(["self=Renamed Self Host"], session.Requests);
        Assert.Equal("  Renamed Self Host  ", box.Text);
        Assert.False(closed);
        Assert.Contains(dialog, window.OwnedWindows);
        session.SetTitle("self", "Stale while saving");
        session.SetTitle("other", "Other refreshed");
        await model.RefreshMetadataAsync();
        Settle(window);
        Assert.Equal(2, VisibleRows(window).Count(t => t == "Newer remote title"));
        Assert.Contains("Other refreshed", VisibleRows(window));
        session.RenameGate.SetResult();
        await Drain(window);
        Assert.True(closed);
        Assert.DoesNotContain(dialog, window.OwnedWindows);

        Assert.Equal("Renamed Self Host", model.Chats.Single(c => c.Id == "self").Title);
        Assert.Equal(2, VisibleRows(window).Count(t => t == "Renamed Self Host"));
        Assert.Equal(selected?.Id, model.Selected?.Id);
        Assert.Same(transcript, model.Transcript);
        Assert.Same(history, model.HistoryLoaded);
        Assert.Equal("Renamed Self Host", model.Title);
        Assert.Equal("unselected draft", model.Draft);
        Assert.Contains("Other refreshed", VisibleRows(window));

        await model.RefreshMetadataAsync();
        Settle(window);
        Assert.Equal(2, VisibleRows(window).Count(t => t == "Renamed Self Host"));
    }

    [AvaloniaFact]
    public async Task RefreshAsUserTypesDoesNotDiscardTheNewTitle()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model, session) = (fixture.Window, fixture.Model, fixture.Session);
        var dialog = OpenRename(window, SelfHost, recents: true);
        var box = Box(dialog);
        dialog.KeyTextInput("Typed before refresh");
        output.WriteLine($"Before refresh: text={box.Text}; enabled={Save(dialog).IsEnabled}");
        session.SetTitle("self", "Refreshed before next input");
        await model.RefreshMetadataAsync();
        Settle(dialog);
        output.WriteLine($"After refresh: live={model.Chats.Single(c => c.Id == "self").Title}; text={box.Text}; enabled={Save(dialog).IsEnabled}");
        Assert.Equal("Typed before refresh", box.Text);
        Assert.True(Save(dialog).IsEnabled);
        Click(Save(dialog));
        await Drain(window);
        Assert.Equal(["self=Typed before refresh"], session.Requests);
    }

    [AvaloniaFact]
    public async Task ActiveRowRenamePreservesTheRunningTurnAndDraft()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model, session) = (fixture.Window, fixture.Model, fixture.Session);
        model.Draft = "Synthetic running prompt";
        var turn = model.Send();
        try
        {
            Assert.True(model.CanStop);
            Assert.Equal("sel", session.SendingId);
            model.Draft = "next draft";
            var transcript = model.Transcript;
            var history = model.HistoryLoaded;
            Settle(window);

            var dialog = OpenRename(window, "Synthetic Selected");
            dialog.KeyTextInput("Active renamed");
            Settle(dialog);
            Assert.Equal("Active renamed", Box(dialog).Text);
            Assert.True(Save(dialog).IsEnabled);
            Click(Save(dialog));
            await Drain(window);
            output.WriteLine($"Active save: requests={string.Join(", ", session.Requests)}; selected={model.Selected?.Id}; running={model.CanStop}; draft={model.Draft}");
            Assert.Equal(["sel=Active renamed"], session.Requests);
            Assert.Equal("sel", model.Selected?.Id);
            Assert.Equal("Active renamed", model.Title);
            Assert.Contains("Active renamed", VisibleRows(window));
            Assert.True(model.CanStop);
            Assert.False(turn.IsCompleted);
            Assert.Same(transcript, model.Transcript);
            Assert.Same(history, model.HistoryLoaded);
            Assert.Equal("next draft", model.Draft);
        }
        finally
        {
            session.TurnGate.TrySetResult();
            await turn;
        }
    }

    [AvaloniaFact]
    public async Task SelectedRowRenameRefreshesHeaderAndRecapTitle()
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model) = (fixture.Window, fixture.Model);
        var dialog = OpenRename(window, "Synthetic Selected");
        Assert.True(Box(dialog).IsFocused);
        dialog.KeyTextInput("Selected Renamed");
        Settle(dialog);
        output.WriteLine($"Enter preflight: text={Box(dialog).Text}; enabled={Save(dialog).IsEnabled}; focused={Box(dialog).IsFocused}");
        Assert.Equal("Selected Renamed", Box(dialog).Text);
        Assert.True(Save(dialog).IsEnabled);
        dialog.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        if (dialog.IsVisible) dialog.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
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
        Click(Save(dialog));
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

    [AvaloniaTheory]
    [InlineData("Synthetic Selected", "sel")]
    [InlineData("Synthetic Other", "other")]
    public async Task DoubleLeftClickOpensRenameWithTheTitleSelected(string title, string id)
    {
        await using var fixture = await Fixture.StartAsync();
        var (window, model, session) = (fixture.Window, fixture.Model, fixture.Session);
        var row = ChatButton(window, title, recents: false);
        var point = Center(row, window);
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Assert.Equal(id, model.Selected?.Id);
        Assert.Empty(window.OwnedWindows);

        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Settle(window);
        var dialog = Assert.Single(window.OwnedWindows);
        Assert.Equal("Rename chat", dialog.Title);
        var box = Box(dialog);
        Assert.True(box.IsFocused);
        Assert.Equal(title, box.SelectedText);

        dialog.KeyTextInput("Discard this title");
        dialog.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        if (dialog.IsVisible) dialog.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await Drain(window);
        Assert.Empty(window.OwnedWindows);
        Assert.Empty(session.Requests);
        Assert.Equal(title, model.Chats.Single(c => c.Id == id).Title);
    }

    [AvaloniaFact]
    public async Task DoubleRightClickDoesNotOpenRenameOrSelectTheChat()
    {
        await using var fixture = await Fixture.StartAsync();
        var window = fixture.Window;
        var point = Center(ChatButton(window, "Synthetic Other", recents: false), window);
        window.MouseMove(point);
        for (var i = 0; i < 2; i++)
        {
            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
        }
        Settle(window);
        Assert.Empty(window.OwnedWindows);
        Assert.Equal("sel", fixture.Model.Selected?.Id);
    }

    [AvaloniaFact]
    public async Task DoubleClickOnRowPinDoesNotOpenRename()
    {
        await using var fixture = await Fixture.StartAsync();
        var window = fixture.Window;
        var row = RowButtons(window, "Synthetic Other", recents: false);
        Assert.DoesNotContain(row, b => b.Flyout != null || AutomationProperties.GetName(b) == "Chat actions");
        var point = Center(Assert.Single(row, b => b.Classes.Contains("pin")), window);
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Settle(window);
        Assert.Empty(window.OwnedWindows);
        Assert.Equal("sel", fixture.Model.Selected?.Id);
    }

    // Rows have no … menu; a double left click on the title is the sidebar rename path.
    private Window OpenRename(Window window, string title, bool recents = false)
    {
        var row = ChatButton(window, title, recents);
        var context = Assert.IsType<SidebarEntry>(row.DataContext);
        output.WriteLine($"Rename target: id={context.Chat?.Id}; title={context.Chat?.Title}; recents copy={context.HasProjectCopy}");
        var point = Center(row, window);
        window.MouseMove(point);
        for (var i = 0; i < 2; i++)
        {
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
        }
        Settle(window);
        var dialog = Assert.Single(window.OwnedWindows);
        Assert.Equal("Rename chat", dialog.Title);
        return dialog;
    }

    private static void Click(Control control)
    {
        var root = Assert.IsAssignableFrom<TopLevel>(TopLevel.GetTopLevel(control));
        var point = Center(control, root);
        root.MouseMove(point);
        root.MouseDown(point, MouseButton.Left);
        root.MouseUp(point, MouseButton.Left);
    }

    private static Point Center(Control control, TopLevel root) =>
        Assert.IsType<Point>(control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), root));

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

    private static Button ChatButton(Window window, string title, bool recents)
    {
        window.UpdateLayout();
        return window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Content is TextBlock t && t.Text == title &&
                b.DataContext is SidebarEntry entry && entry.HasProjectCopy == recents);
    }

    private static Button[] RowButtons(Window window, string title, bool recents)
    {
        var row = ChatButton(window, title, recents);
        window.MouseMove(Center(row, window));
        Settle(window);
        return row.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("chat-row"))
            .GetVisualDescendants().OfType<Button>().ToArray();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required string DirectoryPath { get; init; }
        public required MainWindow Window { get; init; }
        public required WorkspaceViewModel Model { get; init; }
        public required Session Session { get; init; }

        public static async Task<Fixture> StartAsync()
        {
            var session = new Session();
            var model = new WorkspaceViewModel();
            await model.LoadAsync(session, "fixture", default);
            var directory = Directory.CreateTempSubdirectory("sidebar-rename-");
            await model.ConfigureNavigationAsync("fixture", new ChatNavigation(Path.Combine(directory.FullName, "nav.json")));
            model.OpenChat(model.Chats.Single(c => c.Id == "self"));
            await model.HistoryLoaded;
            model.Draft = "unselected draft";
            model.Selected = model.Chats.Single(c => c.Id == "sel");
            await model.HistoryLoaded;
            model.Draft = "selected draft";
            var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
            window.Show();
            Settle(window);
            return new() { DirectoryPath = directory.FullName, Window = window, Model = model, Session = session };
        }

        public ValueTask DisposeAsync()
        {
            foreach (var owned in Window.OwnedWindows.ToArray()) owned.Close();
            Window.Close();
            Session.Dispose();
            Directory.Delete(DirectoryPath, recursive: true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Session : IAgentSession, IChatRenameSession, ITurnSession
    {
        public string? PinnedConversation => "sel";
        public string? SendingId { get; private set; }
        public TaskCompletionSource TurnGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            SendingId = id;
            await TurnGate.Task.WaitAsync(token);
            yield break;
        }

        private readonly DateTimeOffset activity = DateTimeOffset.UtcNow;
        private readonly List<(string Id, string Title)> titles =
            [("sel", "Synthetic Selected"), ("self", SelfHost), ("other", "Synthetic Other")];
        public List<string> Requests { get; } = [];
        public void Remove(string id) => titles.RemoveAll(t => t.Id == id);

        public TaskCompletionSource? RenameGate { get; set; }

        public void SetTitle(string id, string title) => titles[titles.FindIndex(t => t.Id == id)] = (id, title);

        public async Task<bool> RenameAsync(string id, string title, CancellationToken token)
        {
            Requests.Add($"{id}={title}");
            if (RenameGate is { } gate) await gate.Task.WaitAsync(token);
            if (!titles.Any(t => t.Id == id)) return false;
            SetTitle(id, title);
            return true;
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
