using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;
using static Cercano.Desktop.WindowTests.SidebarRowHoverWindowTests;

namespace Cercano.Desktop.WindowTests;

public sealed class SidebarArchiveWindowTests
{
    private const string Target = "Archive target";
    private const string Stored = "Stored notes";
    private const string Working = "Working chat";

    [AvaloniaFact]
    public async Task ArchiveAndRestoreClicksMoveThePinnedChatWithoutNavigating()
    {
        using var fixture = await Fixture.StartAsync();
        var (window, model, session) = (fixture.Window, fixture.Model, fixture.Session);
        var transcript = model.Transcript;
        var archive = Action(window, Target, "Archive chat");
        var strip = Assert.IsType<Grid>(archive.Parent);
        Assert.Equal(0, strip.Opacity);
        Assert.False(strip.IsHitTestVisible);
        Assert.True(archive.Focus(NavigationMethod.Tab));
        Settle(window);
        Assert.Equal(1, strip.Opacity);
        Assert.True(strip.IsHitTestVisible);

        ClickAction(window, Target, "Archive chat");
        var request = Assert.Single(session.Changes);
        Assert.Equal(("target", true), (request.Id, request.Archived));
        Assert.False(model.Selected?.Archived);
        Assert.Equal("PINNED", Named<ListBox>(window, "ChatList").Items.OfType<SidebarEntry>().First().Label);
        request.Reply.SetResult(true);
        await WaitUntilAsync(window, () => model.Selected?.Archived == true);

        Assert.DoesNotContain(Entries(window), e => e.Label == "PINNED" || e.Chat?.Id == "target");
        Click(window, Header(window, "Expand Archived"));
        var entries = Entries(window);
        var archiveHeader = Array.FindIndex(entries, e => e.ArchiveHeader);
        Assert.True(archiveHeader > 0);
        Assert.Equal(new[] { "target", "stored", "another" }, entries.Skip(archiveHeader + 1).Select(e => e.Chat?.Id));
        Assert.Single(entries, e => e.Chat?.Id == "target" && e.Pinned && e.Selected);
        Assert.Contains("selected", Row(window, Target).Classes);

        ClickAction(window, Target, "Restore chat");
        Assert.Equal(2, session.Changes.Count);
        request = session.Changes[1];
        Assert.Equal(("target", false), (request.Id, request.Archived));
        request.Reply.SetResult(true);
        await WaitUntilAsync(window, () => model.Selected?.Archived == false);

        Assert.Equal("PINNED", Entries(window)[0].Label);
        Assert.Single(Entries(window), e => e.Chat?.Id == "target" && e.Pinned && !e.Archived);
        Assert.Same(transcript, model.Transcript);
        Assert.Equal("target", model.Selected?.Id);
        Assert.Equal("unsent draft", model.Draft);
        Assert.Equal(new[] { "target" }, session.HistoryReads);
        var navigation = fixture.Navigation.Get(Fixture.Scope);
        Assert.Equal(new[] { "target" }, navigation.Pins);
        Assert.Equal(new[] { "working", "stored" }, navigation.Recents);
    }

    [AvaloniaFact]
    public async Task RejectedArchiveKeepsTheRowAndReportsFailure()
    {
        using var fixture = await Fixture.StartAsync();
        var (window, model, session) = (fixture.Window, fixture.Model, fixture.Session);
        var selected = model.Selected;
        var transcript = model.Transcript;
        var before = Entries(window);

        ClickAction(window, Target, "Archive chat");
        var request = Assert.Single(session.Changes);
        request.Reply.SetResult(false);
        await WaitUntilAsync(window, () => model.Status.Contains("Could not confirm"));

        Assert.Equal(before, Entries(window));
        Assert.False(model.Chats.Single(c => c.Id == "target").Archived);
        Assert.Same(selected, model.Selected);
        Assert.Same(transcript, model.Transcript);
        Assert.Equal("unsent draft", model.Draft);
        Assert.NotNull(Action(window, Target, "Archive chat"));
    }

    [AvaloniaFact]
    public async Task SearchFindsArchivedMatchesWithoutChangingTheFoldOrNormalBuckets()
    {
        using var fixture = await Fixture.StartAsync();
        var window = fixture.Window;
        var entries = Entries(window);
        Assert.Equal("Show 1 more · 1 hidden", Assert.Single(entries, e => e.Paging).Label);
        Assert.Equal("Archived", entries[^1].Label);
        Assert.DoesNotContain(entries, e => e.Chat?.Id == "stored");
        Assert.DoesNotContain(entries, e => e.ProjectKey == "/archived-only");
        Assert.Equal(2, entries.Count(e => e.Chat?.Id == "working")); // Recent and project copies.

        var search = Named<TextBox>(window, "ChatSearch");
        Click(window, search);
        window.KeyTextInput("stored");
        Settle(window);
        Assert.Collection(Entries(window),
            e => Assert.True(e.ArchiveHeader && !e.Collapsed),
            e => Assert.Equal("stored", e.Chat?.Id));
        Assert.NotNull(Action(window, Stored, "Restore chat"));

        search.SelectAll();
        window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
        Settle(window);
        Assert.True(Entries(window)[^1].Collapsed);
        Assert.DoesNotContain(Entries(window), e => e.Chat?.Id == "stored");
        Click(window, Header(window, "Expand Archived"));
        Assert.Single(Entries(window), e => e.Chat?.Id == "stored");
        Click(window, Header(window, "Collapse Archived"));
        Assert.DoesNotContain(Entries(window), e => e.Chat?.Id == "stored");
        Assert.Empty(fixture.Session.Changes);
    }

    private static SidebarEntry[] Entries(Window window) => Named<ListBox>(window, "ChatList").Items.OfType<SidebarEntry>().ToArray();

    private static Button Header(Window window, string name) =>
        Assert.Single(Named<ListBox>(window, "ChatList").GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == name);

    private static Button Action(Window window, string title, string name) =>
        Assert.Single(Row(window, title).GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == name);

    private static void ClickAction(Window window, string title, string name)
    {
        window.MouseMove(InWindow(window, Title(window, title)).Center);
        Settle(window);
        var button = Action(window, title, name);
        Assert.True(Assert.IsType<Grid>(button.Parent).IsHitTestVisible);
        Click(window, button);
    }

    private static void Click(Window window, Control control)
    {
        var point = InWindow(window, control).Center;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Settle(window);
    }

    private static async Task WaitUntilAsync(Window window, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        do
        {
            Settle(window);
            if (condition()) return;
            await Task.Delay(10);
        } while (DateTime.UtcNow < deadline);
        Assert.Fail("The archive change did not settle.");
    }

    private sealed class Fixture : IDisposable
    {
        private const string Identity = "archive-test";
        public static readonly string Scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Identity)));
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("desktop-sidebar-archive-");
        private readonly CancellationTokenSource lifetime = new();
        public Session Session { get; } = new();
        public WorkspaceViewModel Model { get; } = new();
        public ChatNavigation Navigation { get; private set; } = null!;
        public MainWindow Window { get; private set; } = null!;

        public static async Task<Fixture> StartAsync()
        {
            var fixture = new Fixture();
            try
            {
                await fixture.Model.LoadAsync(fixture.Session, Identity, fixture.lifetime.Token);
                var navigation = fixture.Navigation = new ChatNavigation(Path.Combine(fixture.root.FullName, "navigation.json"));
                navigation.SetPinned(Scope, "target", true);
                navigation.RecordExplicitOpen(Scope, "stored");
                navigation.RecordExplicitOpen(Scope, "working");
                navigation.SetProjectExpanded(Scope, "/synthetic/project", true); // Folders start folded.
                await fixture.Model.ConfigureNavigationAsync(Identity, navigation);
                fixture.Model.Selected = fixture.Model.Chats.Single(c => c.Id == "target");
                await fixture.Model.HistoryLoaded;
                fixture.Model.Draft = "unsent draft";
                fixture.Window = new MainWindow { DataContext = fixture.Model, Width = 1440, Height = 860 };
                fixture.Window.Show();
                Park(fixture.Window);
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            lifetime.Cancel();
            Window?.Close();
            lifetime.Dispose();
            Session.Dispose();
            root.Delete(recursive: true);
        }
    }

    private sealed class Session : IAgentSession, IChatArchiveSession
    {
        public sealed record Change(string Id, bool Archived)
        {
            public TaskCompletionSource<bool> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        public List<Change> Changes { get; } = [];
        public List<string> HistoryReads { get; } = [];

        public Task<bool> SetChatArchivedAsync(string id, bool archived, CancellationToken token)
        {
            var change = new Change(id, archived);
            Changes.Add(change);
            return change.Reply.Task.WaitAsync(token);
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token)
        {
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult<IReadOnlyList<ChatSummary>>([
                new("target", Target, "/synthetic/project", "", now),
                new("working", Working, "/synthetic/project", "", now),
                new("old", "Old chat", "/synthetic/project", "", now.AddDays(-40)),
                new("stored", Stored, "/synthetic/project", "", now.AddDays(-40), Archived: true),
                new("another", "Another archive", "/archived-only", "", now.AddDays(-41), Archived: true)
            ]);
        }

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            HistoryReads.Add(id);
            await Task.CompletedTask;
            yield return new(false, [new() { Id = "history", Role = "assistant", Content = "Synthetic history" }]);
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
