using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Grpc.Core;
using Wire = global::Agent;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Phase 5 item 2-4 edge: MainWindow.DataContext switches to another workspace while the real
// organizer overlay is open. The overlay must not stay over the new workspace with buttons bound
// to the old one; a late Analyze answer for the old workspace must not reappear or write; Escape
// and focus must still behave. Synthetic chats, in-memory stores, isolated HOME only.
public sealed partial class ProjectOrganizerWindowTests
{
    private sealed class OrganizerSession(Store store, Task<OrganizerSuggestions>? gate = null)
        : IAgentSession, IProjectSession, IProjectOrganizerSession
    {
        public int Analyses { get; private set; }
        private readonly Session inner = new(store);

        // Ignores cancellation on purpose: the answer arrives late even after Cancel or a switch.
        public async Task<OrganizerSuggestions> AnalyzeProjectsAsync(OrganizerAnalysisRequest request, CancellationToken token)
        {
            Analyses++;
            if (gate != null) return await gate;
            await Task.Yield();
            return Suggest(store.Revision);
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => inner.ListAsync(token);
        public Task<Wire.ProjectSnapshot> GetProjectSnapshotAsync(CancellationToken token) => inner.GetProjectSnapshotAsync(token);
        public Task<Wire.ProjectMutationResponse> MutateProjectsAsync(Wire.ProjectMutationRequest request, CancellationToken token) =>
            inner.MutateProjectsAsync(request, token);
        public Task<Wire.ProjectMutationResponse> UndoProjectActionAsync(Wire.UndoProjectActionRequest request, CancellationToken token) =>
            inner.UndoProjectActionAsync(request, token);
        public Task<Wire.CreateProjectChatResponse> CreateProjectChatAsync(Wire.CreateProjectChatRequest request, CancellationToken token) =>
            inner.CreateProjectChatAsync(request, token);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => inner.ReadHistoryAsync(id, token);
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private static OrganizerSuggestions Suggest(long revision) =>
        new(revision, [], [new OrganizerNewSuggestion("Loose work", ["loose"])], []);

    private sealed class ContextPair : IAsyncDisposable
    {
        private readonly HomeScope home = new();
        private readonly CancellationTokenSource lifetime = new();
        public Store StoreA { get; } = new();
        public Store StoreB { get; } = new();
        public TaskCompletionSource<OrganizerSuggestions> Late { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public OrganizerSession SessionA { get; private set; } = null!;
        public OrganizerSession SessionB { get; private set; } = null!;
        public WorkspaceViewModel A { get; } = new() { LateTitleDelays = [] };
        public WorkspaceViewModel B { get; } = new() { LateTitleDelays = [] };
        public MainWindow Window { get; private set; } = null!;

        public static async Task<ContextPair> StartAsync()
        {
            var p = new ContextPair();
            try
            {
                p.SessionA = new OrganizerSession(p.StoreA, p.Late.Task);
                p.SessionB = new OrganizerSession(p.StoreB);
                await Load(p.A, p.SessionA, "agent-a");
                await Load(p.B, p.SessionB, "agent-b");
                p.Window = new MainWindow { DataContext = p.A, Width = 1440, Height = 860 };
                p.Window.Show();
                Settle(p.Window);
                return p;
            }
            catch
            {
                await p.DisposeAsync();
                throw;
            }

            async Task Load(WorkspaceViewModel model, OrganizerSession session, string agent)
            {
                var nav = new ChatNavigation(Path.Combine(p.home.Folder.FullName, agent, "chat-navigation.json"));
                await model.ConfigureNavigationAsync(agent, nav);
                await model.LoadAsync(session, agent, p.lifetime.Token);
                await model.HistoryLoaded;
                await model.RefreshProjectsAsync();
                model.AnswerOrganizerInvitation(); // these tests open the organizer themselves
            }
        }

        public ValueTask DisposeAsync()
        {
            Late.TrySetResult(Suggest(0));
            lifetime.Cancel();
            foreach (var owned in Window?.OwnedWindows.ToArray() ?? []) owned.Close();
            Window?.Close();
            lifetime.Dispose();
            home.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static Button OverlayButton(MainWindow window, string tag) =>
        Assert.Single(window.ProjectOrganizerOverlay!.GetVisualDescendants().OfType<Button>(), b => b.Tag as string == tag && b.IsEffectivelyVisible);

    private static Control MainSurfaceOf(MainWindow window) =>
        Assert.Single(window.GetVisualDescendants().OfType<Grid>(), g => g.Name == "MainSurface");

    // Opens A's organizer from the lasting entry point and starts an analysis that answers late.
    private static async Task<Button> OpenAndAnalyzeAsync(ContextPair p)
    {
        var entry = Named(p.Window, "Organize projects");
        Assert.True(entry.Focus(NavigationMethod.Tab));
        Press(p.Window, PhysicalKey.Enter);
        Assert.True(p.Window.ProjectOrganizerOpen);
        Assert.Equal(OrganizerStep.Scope, p.A.OrganizerStep);
        Click(p.Window, OverlayButton(p.Window, "organizer-analyze"));
        await WaitAsync(p.Window, () => p.A.OrganizerStep == OrganizerStep.Analyzing);
        Assert.Equal(1, p.SessionA.Analyses);
        return entry;
    }

    [AvaloniaFact]
    public async Task SwitchingContextHidesTheOverlayAndReleasesTheWindow()
    {
        await using var p = await ContextPair.StartAsync();
        await OpenAndAnalyzeAsync(p);
        Assert.False(MainSurfaceOf(p.Window).IsEnabled);

        p.Window.DataContext = p.B;
        Settle(p.Window);

        Assert.False(p.Window.ProjectOrganizerOpen); // nothing from A is drawn over B
        Assert.True(MainSurfaceOf(p.Window).IsEnabled);
        Assert.Equal(OrganizerStep.Closed, p.B.OrganizerStep);
        var focused = p.Window.FocusManager?.GetFocusedElement() as Visual;
        Assert.NotNull(focused);
        Assert.DoesNotContain(p.Window.ProjectOrganizerOverlay!, focused!.GetVisualAncestors()); // focus left the hidden card
    }

    [AvaloniaFact]
    public async Task LateAnalyzeAnswerForThePreviousContextNeverReappearsOrWrites()
    {
        await using var p = await ContextPair.StartAsync();
        await OpenAndAnalyzeAsync(p);
        p.Window.DataContext = p.B;
        Settle(p.Window);

        p.Late.SetResult(Suggest(p.StoreA.Revision));
        await Task.Delay(50);
        Settle(p.Window);

        Assert.False(p.Window.ProjectOrganizerOpen);
        Assert.True(MainSurfaceOf(p.Window).IsEnabled);
        Assert.Equal(OrganizerStep.Closed, p.B.OrganizerStep);
        Assert.Null(p.B.OrganizerReview);
        Assert.Equal(0, p.StoreA.Applies);
        Assert.Equal(0, p.StoreB.Applies);
        Assert.Equal(0, p.SessionB.Analyses);
    }

    [AvaloniaFact]
    public async Task EscapeAfterSwitchDoesNotTouchThePreviousContextAndBOrganizerWorks()
    {
        await using var p = await ContextPair.StartAsync();
        await OpenAndAnalyzeAsync(p);
        p.Window.DataContext = p.B;
        Settle(p.Window);
        p.Late.SetResult(Suggest(p.StoreA.Revision));
        await Task.Delay(50);
        Settle(p.Window);
        var aStep = p.A.OrganizerStep;

        Press(p.Window, PhysicalKey.Escape);
        Assert.Equal(aStep, p.A.OrganizerStep); // Escape in B does not drive A's organizer
        Assert.False(p.Window.ProjectOrganizerOpen);

        // B's own organizer opens fresh, Escape closes it and focus returns to the entry point.
        var entry = Named(p.Window, "Organize projects");
        Assert.True(entry.Focus(NavigationMethod.Tab));
        Press(p.Window, PhysicalKey.Enter);
        Assert.True(p.Window.ProjectOrganizerOpen);
        Assert.Equal(OrganizerStep.Scope, p.B.OrganizerStep);
        Assert.NotNull(OverlayButton(p.Window, "organizer-analyze"));
        Press(p.Window, PhysicalKey.Escape);
        Assert.False(p.Window.ProjectOrganizerOpen);
        Assert.Equal(OrganizerStep.Closed, p.B.OrganizerStep);
        Assert.True(entry.IsFocused);
        Assert.True(MainSurfaceOf(p.Window).IsEnabled);
        Assert.Equal(0, p.StoreA.Applies + p.StoreB.Applies);
    }

    [AvaloniaFact]
    public async Task SwitchingBackShowsThePreviousContextsKeptReview()
    {
        await using var p = await ContextPair.StartAsync();
        await OpenAndAnalyzeAsync(p);
        p.Window.DataContext = p.B;
        Settle(p.Window);
        p.Late.SetResult(Suggest(p.StoreA.Revision));
        await Task.Delay(50);
        Settle(p.Window);

        p.Window.DataContext = p.A;
        Settle(p.Window);
        // A's run kept going on its own connection; its review is shown live from A's state.
        Assert.Equal(OrganizerStep.Review, p.A.OrganizerStep);
        Assert.True(p.Window.ProjectOrganizerOpen);
        Assert.False(MainSurfaceOf(p.Window).IsEnabled);
        Assert.NotNull(OverlayButton(p.Window, "organizer-continue"));
        Press(p.Window, PhysicalKey.Escape);
        Assert.False(p.Window.ProjectOrganizerOpen);
        Assert.Equal(OrganizerStep.Closed, p.A.OrganizerStep);
        Assert.True(MainSurfaceOf(p.Window).IsEnabled);
        Assert.Equal(0, p.StoreA.Applies);
    }

    [AvaloniaFact]
    public async Task ReviewEditsSurviveSwitchingAwayAndBack()
    {
        await using var p = await ContextPair.StartAsync();
        await OpenAndAnalyzeAsync(p);
        p.Late.SetResult(Suggest(p.StoreA.Revision));
        await WaitAsync(p.Window, () => p.A.OrganizerStep == OrganizerStep.Review);
        var more = OverlayButton(p.Window, "more:new:1");
        Click(p.Window, more);
        Activate(Items(more.ContextMenu!).Single(i => (string?)i.Header == "Rename…"));
        Settle(p.Window);
        var name = Assert.Single(p.Window.ProjectOrganizerOverlay!.GetVisualDescendants().OfType<TextBox>(),
            t => (t.Tag as string)?.StartsWith("name:", StringComparison.Ordinal) == true);
        name.Text = "Edited name";
        Settle(p.Window);

        p.Window.DataContext = p.B;
        Settle(p.Window);
        Assert.False(p.Window.ProjectOrganizerOpen);
        p.Window.DataContext = p.A;
        Settle(p.Window);

        Assert.True(p.Window.ProjectOrganizerOpen);
        var again = Assert.Single(p.Window.ProjectOrganizerOverlay!.GetVisualDescendants().OfType<TextBox>(),
            t => (t.Tag as string)?.StartsWith("name:", StringComparison.Ordinal) == true);
        Assert.Equal("Edited name", again.Text);
        Assert.Equal("Edited name", Assert.Single(p.A.OrganizerReview!.NewGroups).Name);
        Assert.Equal(0, p.StoreA.Applies + p.StoreB.Applies);
    }
}
