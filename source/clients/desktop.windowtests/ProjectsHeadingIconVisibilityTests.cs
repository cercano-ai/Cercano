using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using Grpc.Core;
using Xunit;
using Wire = global::Agent;
using static Cercano.Desktop.WindowTests.SidebarRowHoverWindowTests;

namespace Cercano.Desktop.WindowTests;

// The PROJECTS heading icons must really paint, not merely exist. Their gate opens with the first
// project snapshot, so one failed read at startup must not hide them until the window is reactivated.
// Synthetic in-memory session only.
public sealed class ProjectsHeadingIconVisibilityTests
{
    private static readonly string[] Names = ["SidebarNewProject", "SidebarOrganizeProjects"];

    [AvaloniaTheory]
    [InlineData(StatusCode.Unavailable)]
    [InlineData(StatusCode.DeadlineExceeded)]
    public async Task IconsPaintAfterTheFirstSnapshotReadFails(StatusCode code)
    {
        var session = new Session(code, failures: 2);
        var (window, model) = await OpenAsync(session);
        try
        {
            Assert.Equal(ProjectSupport.Unknown, model.ProjectSupport);
            Assert.All(Names, n => Assert.Equal(0, Ink(window, n))); // unknown support: no project actions yet

            for (var i = 0; i < 200 && !model.CanOrganizeProjects; i++) { await Task.Delay(20); Settle(window); }
            Assert.Equal(3, session.Reads);
            Assert.True(model.CanOrganizeProjects, "the first project snapshot was never read again");

            foreach (var theme in Palette.Names)
            {
                Palette.Apply(window, theme);
                Park(window);
                foreach (var name in Names)
                    Assert.True(Ink(window, name) >= 20, $"{theme} {name} at rest paints {Ink(window, name)} pixels");
                foreach (var name in Names)
                {
                    window.MouseMove(InWindow(window, Action(window, name)).Center);
                    Settle(window);
                    Assert.True(Ink(window, name) >= 20, $"{theme} {name} hovered paints {Ink(window, name)} pixels");
                }
            }
            Palette.Apply(window, Palette.Names[0]);
            Park(window);
            Capture(window);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task AgentsWithoutProjectsAreNotReadAgainAndPaintNoIcons()
    {
        var session = new Session(StatusCode.Unimplemented, failures: int.MaxValue);
        var (window, model) = await OpenAsync(session);
        try
        {
            await Task.Delay(300);
            Settle(window);
            Assert.Equal(ProjectSupport.Unsupported, model.ProjectSupport);
            Assert.Equal(1, session.Reads);
            Assert.All(Names, n => Assert.Equal(0, Ink(window, n)));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task RetriesAreBounded()
    {
        var session = new Session(StatusCode.Unavailable, failures: int.MaxValue);
        var (window, model) = await OpenAsync(session);
        try
        {
            await Task.Delay(500);
            Settle(window);
            Assert.Equal(1 + model.ProjectRetryDelays.Count, session.Reads);
            Assert.Equal(ProjectSupport.Unknown, model.ProjectSupport);
        }
        finally { window.Close(); }
    }

    private static async Task<(MainWindow, WorkspaceViewModel)> OpenAsync(Session session)
    {
        var model = new WorkspaceViewModel
        {
            LateTitleDelays = [],
            MetadataRefreshInterval = TimeSpan.FromHours(1), // no help from window activation
            ProjectRetryDelays = [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20)],
        };
        await model.LoadAsync(session, "fixture", CancellationToken.None);
        var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
        Palette.Apply(window, Palette.Names[0]);
        return (Show(window), model);
    }

    private static MainWindow Show(MainWindow window)
    {
        window.Show();
        Park(window);
        return window;
    }

    private static Button Action(Window window, string name) =>
        Assert.Single(window.GetVisualDescendants().OfType<Button>(),
            b => b.Name == name && b.DataContext is SidebarEntry { ProjectsSection: true });

    // Pixels in the icon's slot of the real window frame that stand out from the sidebar background.
    // A hidden button has no slot, so it paints nothing.
    private static int Ink(Window window, string name)
    {
        var button = Action(window, name);
        if (!button.IsEffectivelyVisible) return 0;
        var box = InWindow(window, button);
        using var frame = window.CaptureRenderedFrame()!;
        using var pixels = frame.Lock();
        var scale = pixels.Size.Width / window.ClientSize.Width;
        Color At(double x, double y)
        {
            var v = Marshal.ReadInt32(pixels.Address, (int)y * pixels.RowBytes + (int)x * 4);
            return Color.FromRgb((byte)v, (byte)(v >> 8), (byte)(v >> 16)); // channel order doesn't matter for contrast
        }
        var back = At((box.X + 2) * scale, (box.Y + 2) * scale);
        var ink = 0;
        for (var y = Math.Ceiling(box.Y * scale); y < box.Bottom * scale; y++)
            for (var x = Math.Ceiling(box.X * scale); x < box.Right * scale; x++)
            {
                var c = At(x, y);
                if (Math.Max(Math.Abs(c.R - back.R), Math.Max(Math.Abs(c.G - back.G), Math.Abs(c.B - back.B))) >= 48) ink++;
            }
        return ink;
    }

    // Optional evidence: CERCANO_SIDEBAR_ICONS_PNG names a file for a 2x crop of the heading.
    private static void Capture(Window window)
    {
        if (Environment.GetEnvironmentVariable("CERCANO_SIDEBAR_ICONS_PNG") is not { Length: > 0 } path) return;
        var pane = Named<Grid>(window, "ProjectsPane");
        var heading = InWindow(window, Action(window, Names[0]));
        var origin = InWindow(window, pane);
        using var full = new RenderTargetBitmap(new PixelSize((int)(pane.Bounds.Width * 2), (int)(pane.Bounds.Height * 2)), new Vector(192, 192));
        full.Render(pane);
        var crop = new PixelRect(0, (int)((heading.Y - origin.Y - 24) * 2), full.PixelSize.Width, 140);
        using var target = new WriteableBitmap(crop.Size, new Vector(192, 192), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = target.Lock()) full.CopyPixels(crop, fb.Address, fb.RowBytes * fb.Size.Height, fb.RowBytes);
        target.Save(path);
    }

    private sealed class Session(StatusCode code, int failures) : IAgentSession, IProjectSession
    {
        public int Reads { get; private set; }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("one", "Synthetic chat", "/synthetic/alpha", "")]);

        public Task<Wire.ProjectSnapshot> GetProjectSnapshotAsync(CancellationToken token) => ++Reads <= failures
            ? Task.FromException<Wire.ProjectSnapshot>(new RpcException(new(code, "")))
            : Task.FromResult(new Wire.ProjectSnapshot
            {
                Revision = 1,
                Projects = { new Wire.ProjectSummary { Id = "p-alpha", Name = "Alpha", MemberCount = 1 } },
                Memberships = { new Wire.ProjectMembership { ConversationId = "one", ProjectId = "p-alpha" } },
            });

        public Task<Wire.ProjectMutationResponse> MutateProjectsAsync(Wire.ProjectMutationRequest request, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<Wire.ProjectMutationResponse> UndoProjectActionAsync(Wire.UndoProjectActionRequest request, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<Wire.CreateProjectChatResponse> CreateProjectChatAsync(Wire.CreateProjectChatRequest request, CancellationToken token) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
