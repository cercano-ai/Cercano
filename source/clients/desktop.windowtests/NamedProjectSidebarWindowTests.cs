using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Grpc.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.WindowTests;

// Phase 3 item 1 in the real window: named groups render as project headers without a folder
// path, fold by keyboard and pointer, and keep the choice through a restart. Synthetic chats,
// an in-memory project snapshot and a temporary navigation file only.
public sealed class NamedProjectSidebarWindowTests
{
    [AvaloniaFact]
    public async Task NamedGroupsFoldByKeyboardAndPointerAndRestoreAfterRestart()
    {
        var root = Directory.CreateTempSubdirectory("desktop-named-projects-");
        var path = Path.Combine(root.FullName, "navigation.json");
        try
        {
            var (model, window) = await Open(path);
            try
            {
                Assert.Equal(["Expand Alpha", "Expand Empty", "Expand Unfiled"], Headers(window).Select(Name));
                // A named header shows its name only: no folder path secondary text.
                var alpha = Header(window, "Expand Alpha");
                Assert.DoesNotContain(alpha.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text?.StartsWith('/') == true);
                Assert.DoesNotContain(ChatTitles(window), t => t == "Filed in repo B");

                // Keyboard: focus the header and press Space.
                Assert.True(alpha.Focus(NavigationMethod.Tab));
                window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                Settle(window);
                Assert.Contains("Filed in repo B", ChatTitles(window));
                Assert.NotNull(Header(window, "Collapse Alpha"));

                // Pointer: click Unfiled.
                Click(window, Header(window, "Expand Unfiled"));
                Assert.Contains("Loose in repo B", ChatTitles(window));
                Click(window, Header(window, "Collapse Unfiled"));
                Assert.DoesNotContain("Loose in repo B", ChatTitles(window));
            }
            finally { window.Close(); }

            var (_, restarted) = await Open(path);
            try
            {
                Assert.Equal(["Collapse Alpha", "Expand Empty", "Expand Unfiled"], Headers(restarted).Select(Name));
                Assert.Contains("Filed in repo B", ChatTitles(restarted));
            }
            finally { restarted.Close(); }
            _ = model;
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task OlderAgentStillShowsFolderHeadersWithPaths()
    {
        var root = Directory.CreateTempSubdirectory("desktop-named-projects-");
        try
        {
            var (_, window) = await Open(Path.Combine(root.FullName, "navigation.json"), older: true);
            try
            {
                Assert.Equal(["Expand /work/repo-a", "Expand /work/repo-b"], Headers(window).Select(Name));
                Assert.Contains(Header(window, "Expand /work/repo-b").GetVisualDescendants().OfType<TextBlock>(),
                    t => t.IsEffectivelyVisible && t.Text == "/work/repo-b");
            }
            finally { window.Close(); }
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task NamedHeadersStayWhenAChatOwnedByAnOlderAgentIsResumedAndLeft()
    {
        var root = Directory.CreateTempSubdirectory("desktop-named-projects-");
        try
        {
            var (model, window) = await Open(Path.Combine(root.FullName, "navigation.json"), pin: "a1");
            try
            {
                model.AdoptChat = _ => { };
                model.ResumeOwner = (_, _) => Task.FromResult<IAgentSession>(new Session(true, "b1"));
                await Select("b1");
                await model.ResumeChat();
                await Check("b1");
                Assert.False(model.CanResumeChat);
                await Select("a1");
                await Check("a1");

                async Task Select(string id)
                {
                    model.Selected = model.Chats.Single(c => c.Id == id);
                    await model.HistoryLoaded;
                }
                async Task Check(string id)
                {
                    await model.HistoryLoaded;
                    Assert.True(await model.RefreshProjectsAsync());
                    Settle(window);
                    Assert.Equal(id, model.Selected?.Id);
                    var names = Headers(window).Select(Name).ToArray();
                    Assert.Contains(names, n => n!.EndsWith(" Alpha", StringComparison.Ordinal));
                    Assert.Contains(names, n => n!.EndsWith(" Unfiled", StringComparison.Ordinal));
                    Assert.DoesNotContain(names, n => n!.Contains("/work/", StringComparison.Ordinal));
                }
            }
            finally { window.Close(); }
        }
        finally { root.Delete(true); }
    }

    private static async Task<(WorkspaceViewModel, Window)> Open(string path, bool older = false, string? pin = null)
    {
        var model = new WorkspaceViewModel { LateTitleDelays = [] };
        await model.ConfigureNavigationAsync("fixture", new ChatNavigation(path));
        await model.LoadAsync(new Session(older, pin), "fixture", CancellationToken.None);
        await model.HistoryLoaded;
        await model.RefreshProjectsAsync();
        var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
        window.Show();
        Settle(window);
        return (model, window);
    }

    private static string? Name(Button b) => AutomationProperties.GetName(b);

    private static Button[] Headers(Window window) =>
        window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && b.DataContext is SidebarEntry { FoldableHeader: true, ArchiveHeader: false })
            .ToArray();

    private static Button Header(Window window, string name) => Headers(window).Single(b => Name(b) == name);

    private static string?[] ChatTitles(Window window) =>
        window.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && t.Classes.Contains("chat-title")).Select(t => t.Text).ToArray();

    private static void Click(Window window, Button button)
    {
        var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseMove(center);
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Settle(window);
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class Session(bool older, string? pin) : IAgentSession, IProjectSession, ITurnSession
    {
        public string? PinnedConversation => pin;
        public IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();
        private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(
            [
                new("a1", "Filed in repo A", "/work/repo-a", "", Now),
                new("b1", "Filed in repo B", "/work/repo-b", "", Now),
                new("loose", "Loose in repo B", "/work/repo-b", "", Now),
            ]);

        public Task<Wire.ProjectSnapshot> GetProjectSnapshotAsync(CancellationToken token)
        {
            if (older) throw new RpcException(new(StatusCode.Unimplemented, ""));
            return Task.FromResult(new Wire.ProjectSnapshot
            {
                Revision = 3,
                Projects =
                {
                    new Wire.ProjectSummary { Id = "p-alpha", Name = "Alpha", MemberCount = 2 },
                    new Wire.ProjectSummary { Id = "p-empty", Name = "Empty", DefaultDir = "/work/empty" },
                },
                Memberships =
                {
                    new Wire.ProjectMembership { ConversationId = "a1", ProjectId = "p-alpha" },
                    new Wire.ProjectMembership { ConversationId = "b1", ProjectId = "p-alpha" },
                },
            });
        }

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
