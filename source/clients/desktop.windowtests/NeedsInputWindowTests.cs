using System.Text.Json;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cercano.Desktop.Tests;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.WindowTests;

/// <summary>Option A of docs/features/desktop/needs-input-comp.html, in the real window.</summary>
public sealed partial class NeedsInputWindowTests
{
    private const string Mine = "mine"; // the attached chat, which receives live requests

    [AvaloniaFact]
    public async Task EveryWaitingChatShowsOnceAboveTheListUntilItIsResolved()
    {
        var old = DateTimeOffset.UtcNow.AddDays(-90).ToUnixTimeSeconds();
        Wire.Conversation[] listed =
        [
            Chat(Mine, "Mine", "/work/cercano"),
            Chat("folded", "Traffic lab", "/work/lunie", paused: true),
            Chat("archived", "Old study", "/work/lunie", paused: true, archived: true),
            Chat("paged", "Ancient chat", "/work/cercano", paused: true, at: old), // behind Show more
            Chat("quiet", "Quiet chat", "/work/lunie"),
        ];
        await WithWindow(listed, async f =>
        {
            Assert.Equal(["folded", "archived", "paged"], f.Waiting());
            Assert.True(f.Section.IsEffectivelyVisible);
            Assert.Equal("3", f.Window.FindControl<TextBlock>("NeedsInputCount")!.Text);
            NoDuplicates();

            // Search filters only the normal list.
            f.Model.Query = "quiet";
            f.Settle();
            Assert.Equal(["folded", "archived", "paged"], f.Waiting());
            Assert.Equal(["quiet"], f.Listed());
            f.Model.Query = "traffic"; // a match is still not repeated below
            f.Settle();
            Assert.Empty(f.Listed());
            f.Model.Query = "";
            f.Settle();

            // Unfolding everything reveals no second copy either.
            f.Model.ToggleProject("/work/lunie");
            f.Model.ToggleArchivedSection();
            f.Settle();
            Assert.Contains("quiet", f.Listed());
            NoDuplicates();

            // Each returns to its own place as it is answered.
            await Resolve(1);
            Assert.Equal(["archived", "paged"], f.Waiting());
            Assert.Contains("folded", f.Listed());
            await Resolve(2);
            Assert.Equal(["paged"], f.Waiting());
            Assert.Contains("archived", f.Listed());
            await Resolve(3);
            Assert.Empty(f.Waiting());
            Assert.False(f.Section.IsVisible);
            Assert.Equal(0, f.List.Bounds.Y); // the list gets all of the space back

            async Task Resolve(int index)
            {
                listed[index].AutonomyPaused = false;
                await f.Model.RefreshMetadataAsync();
                f.Settle();
                NoDuplicates();
            }
            void NoDuplicates() => Assert.Empty(f.Listed().Intersect(f.Waiting()));
        });
    }

    [AvaloniaFact]
    public async Task ClickingAWaitingRowOpensItWithoutChangingSearchOrFolds()
    {
        Wire.Conversation[] listed =
        [
            Chat(Mine, "Mine", "/work/cercano"),
            Chat("a", "Traffic lab", "/work/lunie", paused: true),
            Chat("b", "Browser previews", "/work/lunie", paused: true),
            Chat("quiet", "Quiet chat", "/work/lunie"),
        ];
        await WithWindow(listed, async f =>
        {
            f.Model.Query = "mine";
            f.Settle();
            f.Click("a");
            await f.Model.HistoryLoaded;
            f.Settle();
            Assert.Equal("a", f.Model.Selected?.Id);
            Assert.Equal("mine", f.Model.Query);
            Assert.Equal(["a", "b"], f.Waiting()); // opening is not answering
            Assert.Contains("selected", f.Row("a").Classes);
            Assert.True(Part<Border>(f.Row("a"), "chat-rail").IsVisible);
            Assert.DoesNotContain("selected", f.Row("b").Classes);
            Assert.All(new[] { "a", "b" }, id => Assert.NotNull(Part<Border>(f.Row(id), "input-pulse-layer").Background));

            f.Model.Query = "";
            f.Settle();
            Assert.True(Folded());
            Assert.DoesNotContain("quiet", f.Listed());

            listed[1].AutonomyPaused = false;
            await f.Model.RefreshMetadataAsync();
            f.Settle();
            Assert.Equal(["b"], f.Waiting());
            Assert.True(Folded()); // back in its project, which the user never opened
            Assert.Equal("a", f.Model.Selected?.Id);

            bool Folded() => f.Model.Sidebar.Single(e => e.ProjectKey == "/work/lunie").Collapsed;
        });
    }

    [AvaloniaFact]
    public async Task RowsNameTheProjectAndRequestTypeAndFallBackSafely()
    {
        Wire.Conversation[] listed = [Chat(Mine, "Mine", "/work/cercano"), Chat("p", "Paused chat", "", paused: true)];
        await WithWindow(listed, async f =>
        {
            Assert.Equal("No project · Paused", Detail("p"));
            await f.Ask("1", "unheard-of");
            Assert.Equal("cercano · Needs input", Detail(Mine));
            // Membership is unchanged from here; only the type is.
            await f.Ask("2", "prose");
            Assert.Equal("cercano · Question", Detail(Mine));
            await f.Ask("3", "authentication");
            Assert.Equal("cercano · Sign-in", Detail(Mine));
            await f.Ask("4", "permission");
            Assert.Equal("cercano · Approval", Detail(Mine));
            Assert.Equal("Mine, needs input, cercano · Approval",
                AutomationProperties.GetName(Part<Button>(f.Row(Mine), "chat-open")));
            await f.Close("4");
            Assert.Equal("cercano · Sign-in", Detail(Mine));
            foreach (var id in new[] { "1", "2", "3" }) await f.Close(id);
            Assert.Equal(["p"], f.Waiting());
            var normal = f.Rows(f.List).First(r => Id(r) == Mine);
            Assert.Equal("Mine", AutomationProperties.GetName(Part<Button>(normal, "chat-open")));
            Assert.False(Part<TextBlock>(normal, "needs-input-detail").IsVisible);

            string? Detail(string id)
            {
                var text = Part<TextBlock>(f.Row(id), "needs-input-detail");
                Assert.True(text.IsEffectivelyVisible);
                return text.Text;
            }
        });
    }

    [AvaloniaFact]
    public async Task WaitingRowsKeepTheModeIconPinAndThemeColors()
    {
        var chat = Chat("p", "Paused chat", "/work/lunie", paused: true);
        chat.SessionProfile = "autonomous";
        await WithWindow([Chat(Mine, "Mine", "/work/cercano"), chat], f =>
        {
            var row = f.Row("p");
            var icon = row.GetVisualDescendants().OfType<SidebarModeIcon>().Single();
            Assert.Equal("Autonomous mode", icon.ModeName);
            Assert.True(icon.IsEffectivelyVisible);
            Assert.Equal("Autonomous mode", AutomationProperties.GetHelpText(Part<Button>(row, "chat-open")));
            f.Model.TogglePin(f.Model.Chats.Single(c => c.Id == "p"));
            f.Settle();
            Assert.Equal(["p"], f.Waiting());
            Assert.DoesNotContain("p", f.Listed());
            Assert.True(Part<Button>(f.Row("p"), "pin").Classes.Contains("pinned"));
            foreach (var name in Palette.Names)
            {
                Palette.Apply(f.Window, name);
                f.Settle();
                Assert.Equal(f.Window.Resources["Lime"], f.Window.FindControl<TextBlock>("NeedsInputCount")!.Foreground);
                Assert.Equal(f.Window.Resources["Chat"], Part<TextBlock>(f.Row("p"), "needs-input-detail").Foreground);
            }
            if (Environment.GetEnvironmentVariable("CERCANO_NEEDS_INPUT_CAPTURE") is { Length: > 0 } path)
            {
                Palette.Apply(f.Window, Palette.Names[0]);
                f.Settle();
                using var frame = f.Window.CaptureRenderedFrame()!;
                using var file = File.Create(path);
                frame.Save(file);
            }
            return Task.CompletedTask;
        });
    }

    [AvaloniaTheory]
    [InlineData(100)]
    [InlineData(200)]
    public async Task ManyWaitingChatsScrollUnderAFixedHeaderAndLeaveTheListUsable(int zoom)
    {
        var listed = Enumerable.Range(0, 30).Select(i => Chat($"w{i}", $"Waiting {i}", "/work/lunie", paused: true))
            .Append(Chat(Mine, "Mine", "/work/cercano")).ToArray();
        await WithWindow(listed, f =>
        {
            for (var at = 100; at < zoom; at += 10)
                f.Window.KeyPress(Key.OemPlus, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control,
                    PhysicalKey.Equal, "=");
            f.Settle();
            var area = f.Window.FindControl<Control>("SidebarLists")!.Bounds.Height;
            Assert.True(f.List.Bounds.Height >= area / 2 - 1, $"list {f.List.Bounds.Height} of {area}");
            Assert.True(f.Section.Bounds.Height <= area / 2 + 1);
            Assert.Equal("30", f.Window.FindControl<TextBlock>("NeedsInputCount")!.Text);

            var header = f.Window.FindControl<Control>("NeedsInputHeader")!;
            var before = header.TranslatePoint(default, f.Window);
            var normal = Scroller(f.List).Offset;
            Scroller(f.Needs).ScrollToEnd();
            f.Settle();
            Assert.True(Scroller(f.Needs).Offset.Y > 0);
            Assert.Equal(before, header.TranslatePoint(default, f.Window));
            Assert.Equal(normal, Scroller(f.List).Offset);
            return Task.CompletedTask;
        });
    }

    [AvaloniaFact]
    public async Task ArrivalsAndRefreshesKeepScrollFocusAndSelectionAndSendNoAlerts()
    {
        var listed = Enumerable.Range(0, 60).Select(i => Chat($"c{i}", $"Chat {i}", $"/work/p{i}"))
            .Append(Chat("a", "Traffic lab", "/work/lunie", paused: true))
            .Append(Chat("b", "Browser previews", "/work/lunie"))
            .Append(Chat(Mine, "Mine", "/work/cercano")).ToArray();
        await WithWindow(listed, async f =>
        {
            var alerts = 0;
            var marker = Path.Combine(f.Root, "alerts");
            File.WriteAllText(marker, "");
            f.Model.Alerts = new(marker, () => Task.FromResult(true), () => alerts++, () => true);

            Scroller(f.List).Offset = new Vector(0, 400);
            f.Settle();
            var offset = Scroller(f.List).Offset;
            Assert.Equal(400, offset.Y);
            var button = Part<Button>(f.Row("a"), "chat-open");
            Assert.True(button.Focus(NavigationMethod.Tab));

            // Returning to the window re-reads the list; nothing changed, so the row is not rebuilt.
            await f.Model.RefreshMetadataAsync();
            f.Settle();
            Assert.Same(button, Part<Button>(f.Row("a"), "chat-open"));
            Assert.True(button.IsFocused);

            listed[^2].AutonomyPaused = true;
            await f.Model.RefreshMetadataAsync();
            f.Settle();
            Assert.Equal(["a", "b"], f.Waiting());
            Assert.Equal(offset, Scroller(f.List).Offset);
            Assert.True(Part<Button>(f.Row("a"), "chat-open").IsFocused);

            await f.Ask("1", "prose");
            Assert.Equal(["a", "b", Mine], f.Waiting()); // new arrivals never displace earlier rows
            Assert.Equal(offset, Scroller(f.List).Offset);
            Assert.True(Part<Button>(f.Row("a"), "chat-open").IsFocused);
            Assert.Equal(Mine, f.Model.Selected?.Id);
            Assert.Equal(0, alerts);
        });
    }

    private static Wire.Conversation Chat(string id, string title, string project, bool paused = false, bool archived = false,
        long? at = null) => new()
    {
        Id = id, Title = title, ProjectDir = project, AutonomyPaused = paused, Archived = archived,
        LastTurnAt = at ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()
    };

    private static string? Id(Control row) => (row.DataContext as SidebarEntry)?.Chat?.Id;

    private static T Part<T>(Border row, string name) where T : Control =>
        row.GetVisualDescendants().OfType<T>().Single(c => c.Classes.Contains(name));

    private static ScrollViewer Scroller(ListBox list) => list.GetVisualDescendants().OfType<ScrollViewer>().First();

    private static async Task WithWindow(Wire.Conversation[] listed, Func<Fixture, Task> test)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var root = Directory.CreateTempSubdirectory("desktop-needs-input-");
        try
        {
            var changes = Channel.CreateUnbounded<Wire.InputRequestState>();
            await using var agent = await LoopbackAgent.StartAsync(deadline.Token, credentialsDisabled: true,
                viewer: new(new() { HostInstance = "fixture", Contract = "contract", SchemaVersion = 1 }),
                inputs: new(new Wire.InputRequestState { ConversationId = Mine, Snapshot = true }) { Changes = changes },
                conversations: listed);
            var identity = new Wire.LifecycleIdentity
            { Host = "fixture", Contract = "contract", Schema = 1, Build = "a", Store = Path.Combine(root.FullName, "store") };
            var tokenFile = Path.Combine(root.FullName, "token");
            File.WriteAllText(tokenFile, new string('a', 64));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead);
            var selection = Path.Combine(root.FullName, "owner.json");
            File.WriteAllText(selection, JsonSerializer.Serialize(new { Identity = identity, Endpoint = agent.Address,
                TokenFile = tokenFile, Conversation = Mine, Epoch = "current" }));
            using var session = await AgentSession.AttachPinnedAsync(selection, deadline.Token);
            var model = new WorkspaceViewModel();
            await model.LoadAsync(session, agent.Address, deadline.Token);
            await model.ConfigureNavigationAsync("fixture", new ChatNavigation(Path.Combine(root.FullName, "navigation.json")));
            await model.HistoryLoaded;
            var window = new MainWindow { DataContext = model };
            Palette.Apply(window, Palette.Names[0]);
            try
            {
                window.Show();
                var fixture = new Fixture(window, model, session, changes.Writer, root.FullName);
                fixture.Settle();
                await test(fixture);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root.FullName, recursive: true); }
    }

    private sealed record Fixture(MainWindow Window, WorkspaceViewModel Model, AgentSession Session,
        ChannelWriter<Wire.InputRequestState> Changes, string Root)
    {
        public Control Section => Window.FindControl<Control>("NeedsInputSection") ?? throw new Xunit.Sdk.XunitException("No Needs input section.");
        public ListBox Needs => Window.FindControl<ListBox>("NeedsInputList") ?? throw new Xunit.Sdk.XunitException("No Needs input list.");
        public ListBox List => Window.FindControl<ListBox>("ChatList")!;

        public void Settle()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }

        // Every item, including rows a virtualizing list has not realized.
        private static string[] Ids(ListBox list) =>
            list.Items.OfType<SidebarEntry>().Where(e => e.IsChat).Select(e => e.Chat!.Id).ToArray();
        public string[] Waiting() => Ids(Needs);
        public string[] Listed() => Ids(List);

        public Border[] Rows(ListBox list) => list.GetVisualDescendants().OfType<Border>()
            .Where(b => b.IsEffectivelyVisible && b.Classes.Contains("chat-row")).ToArray();
        public Border Row(string id) => Rows(Needs).Single(r => Id(r) == id);

        public void Click(string id)
        {
            // The second line is part of the same target.
            var text = Part<TextBlock>(Row(id), "needs-input-detail");
            var point = text.TranslatePoint(new Point(10, text.Bounds.Height / 2), Window)!.Value;
            Window.MouseMove(point);
            Window.MouseDown(point, MouseButton.Left);
            Window.MouseUp(point, MouseButton.Left);
            Settle();
        }

        public Task Ask(string id, string kind) => Apply(new() { ConversationId = Mine,
            Opened = { new Wire.InputRequest { Id = id, Kind = kind, Question = "Which one?" } } },
            ids => ids.Contains(id));

        public Task Close(string id) => Apply(new() { ConversationId = Mine, ClosedId = id }, ids => !ids.Contains(id));

        private async Task Apply(Wire.InputRequestState state, Func<string[], bool> seen)
        {
            await Changes.WriteAsync(state);
            var start = System.Diagnostics.Stopwatch.StartNew();
            while (!seen(Session.InputQuestions().RequestIds) || Model.NeedsInput(Mine) != (Session.InputQuestions().RequestIds.Length != 0))
            {
                Assert.True(start.Elapsed < TimeSpan.FromSeconds(3), "The request change never reached the workspace.");
                await Task.Delay(20);
            }
            await Task.Delay(20); // let the watcher's continuation publish a type-only change
            Settle();
        }
    }
}
