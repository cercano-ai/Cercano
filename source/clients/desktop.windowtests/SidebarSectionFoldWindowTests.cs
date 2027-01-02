using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Xunit;
using Wire = global::Agent;
using static Cercano.Desktop.WindowTests.SidebarRowHoverWindowTests;

namespace Cercano.Desktop.WindowTests;

/// The PINNED, RECENTS and PROJECTS section headers fold like the recap (design A of
/// docs/features/desktop/recap-comps.html): only the small Lime ▾/▸ button toggles.
public sealed class SidebarSectionFoldWindowTests
{
    private static readonly string[] Sections = ["PINNED", "RECENTS", "PROJECTS"];

    [AvaloniaFact]
    public async Task OnlyTheTriangleFoldsEachSectionIndependently()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model) = (f.Window, f.Model);
        var lime = Assert.IsAssignableFrom<ISolidColorBrush>(window.FindResource("Lime")).Color;
        var full = Sections.ToDictionary(s => s, s => Contents(model, s));
        Assert.Contains(full["RECENTS"], e => e.Paging); // Show more
        Assert.Contains(full["PROJECTS"], e => e.Paging);
        Assert.Contains(full["PINNED"], e => e.IsChat);

        foreach (var label in Sections)
        {
            var header = Header(window, label);
            var toggle = Toggle(window, label);
            var text = HeaderLabel(header);
            Assert.Equal(new Size(24, 24), toggle.Bounds.Size);
            Assert.True(InWindow(window, toggle).Right <= InWindow(window, text).Left, $"{label} triangle sits left of its label");
            var glyph = Glyph(toggle);
            Assert.Equal("▾", glyph.Text);
            Assert.Equal(lime, Assert.IsAssignableFrom<ISolidColorBrush>(glyph.Foreground).Color);
            Assert.Equal($"Collapse {Name(label)}", AutomationProperties.GetName(toggle));
            Assert.Equal($"Collapse {Name(label)}", ToolTip.GetTip(toggle));
            Assert.Equal($"{Name(label)} expanded", AutomationProperties.GetName(glyph));

            // The label and rule beside the triangle are inert.
            ClickAt(window, InWindow(window, text).Center);
            ClickAt(window, InWindow(window, Rule(header)).Center);
            Assert.True(Expanded(model, label), $"{label} label and rule must not fold");

            // The invisible padding around the glyph is part of the button.
            var box = InWindow(window, toggle);
            ClickAt(window, new Point(box.Left + 1.5, box.Center.Y));
            Assert.False(Expanded(model, label));
            Assert.Empty(Contents(model, label)); // chats and Show more alike
            Assert.Contains(label, SidebarSectionHeaderStyleTests.SectionHeaders(window).Select(h => HeaderLabel(h).Text));
            var folded = Toggle(window, label);
            Assert.Equal("▸", Glyph(folded).Text);
            Assert.Equal($"Expand {Name(label)}", AutomationProperties.GetName(folded));
            Assert.Equal($"{Name(label)} collapsed", AutomationProperties.GetName(Glyph(folded)));
            foreach (var other in Sections.Where(s => s != label))
                Assert.Equal(full[other].Select(Key), Contents(model, other).Select(Key)); // independent
            if (label == "PROJECTS")
            {
                // The header actions stay with the folded header.
                Assert.True(Named<ListBox>(window, "ChatList").GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Name == "SidebarNewProject" && b.IsEffectivelyVisible).IsEffectivelyEnabled);
                Assert.Contains(Named<ListBox>(window, "ChatList").GetVisualDescendants().OfType<Button>(),
                    b => b.Name == "SidebarOrganizeProjects" && b.IsEffectivelyVisible);
            }

            Click(window, folded);
            Assert.True(Expanded(model, label));
            Assert.Equal(full[label].Select(Key), Contents(model, label).Select(Key));
        }
    }

    [AvaloniaFact]
    public async Task PressingTheTriangleDoesNotShrinkIt()
    {
        await using var f = await Fixture.StartAsync();
        var window = f.Window;
        var toggle = Toggle(window, "RECENTS");
        var rest = Rendered(window, toggle);
        window.MouseMove(rest.Center);
        Settle(window);
        window.MouseDown(rest.Center, MouseButton.Left);
        Assert.True(toggle.IsPressed);
        var frames = new List<string>();
        var moved = false;
        for (var i = 0; i < 14; i++)
        {
            Thread.Sleep(15);
            Settle(window);
            var held = Rendered(window, toggle);
            moved |= !rest.Equals(held) || toggle.RenderTransform is { Value.IsIdentity: false };
            frames.Add($"{held.Width:0.###}x{held.Height:0.###}@{held.X:0.###},{held.Y:0.###}");
        }
        window.MouseUp(rest.Center, MouseButton.Left);
        Settle(window);
        Assert.False(moved, $"rest {rest}; " + string.Join("; ", frames));
        Assert.False(Expanded(f.Model, "RECENTS")); // the fold still happens
    }

    [AvaloniaFact]
    public async Task EnterAndSpaceFoldFromTheKeyboardAndKeepFocus()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model) = (f.Window, f.Model);
        var gold = Assert.IsAssignableFrom<ISolidColorBrush>(window.FindResource("Gold")).Color;
        foreach (var label in Sections)
        {
            var toggle = Toggle(window, label);
            Assert.True(toggle.Focusable && toggle.IsTabStop);
            Assert.True(toggle.Focus(NavigationMethod.Tab));
            Settle(window);
            Assert.Equal(gold, Assert.IsAssignableFrom<ISolidColorBrush>(Hit(toggle).BorderBrush).Color);

            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Settle(window);
            Assert.False(Expanded(model, label));
            var focused = Assert.IsType<Button>(window.FocusManager?.GetFocusedElement());
            Assert.Same(Toggle(window, label), focused);
            Assert.Contains(":focus-visible", focused.Classes);

            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            Settle(window);
            Assert.True(Expanded(model, label));
            Assert.Same(Toggle(window, label), window.FocusManager?.GetFocusedElement());
        }
    }

    [AvaloniaFact]
    public async Task FoldingKeepsProjectFoldsNeedsInputSearchAndSelection()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model) = (f.Window, f.Model);
        var selected = model.Selected;
        var waiting = model.WaitingChats.Select(e => e.Chat!.Id).ToArray();
        Assert.Equal(["wait-1"], waiting);
        var projectFolds = ProjectFolds(model);
        Assert.Contains(projectFolds, p => p.Collapsed);
        Assert.Contains(projectFolds, p => !p.Collapsed);

        foreach (var label in Sections) Click(window, Toggle(window, label));
        foreach (var label in Sections) Assert.False(Expanded(model, label));
        Assert.Same(selected, model.Selected);
        Assert.Equal(waiting, model.WaitingChats.Select(e => e.Chat!.Id));
        Assert.True(Named<Border>(window, "NeedsInputSection").IsEffectivelyVisible);

        // Search still shows every match and does not change the saved folds.
        model.Query = "task 11";
        Settle(window);
        Assert.Contains(model.Sidebar, e => e.Chat?.Id == "d-11");
        Assert.False(Toggle(window, "PROJECTS").IsEffectivelyEnabled);
        model.Query = "Pinned alpha";
        Settle(window);
        Assert.Contains(model.Sidebar, e => e.Chat?.Id == "pin-1");
        model.Query = "";
        Settle(window);
        foreach (var label in Sections)
        {
            Assert.False(Expanded(model, label));
            Assert.Empty(Contents(model, label));
        }

        foreach (var label in Sections) Click(window, Toggle(window, label));
        Assert.Equal(projectFolds, ProjectFolds(model)); // nested project folds survive
        Assert.Same(selected, model.Selected);
        Assert.Equal(waiting, model.WaitingChats.Select(e => e.Chat!.Id));
    }

    [AvaloniaFact]
    public async Task EachFoldIsRememberedAcrossRestart()
    {
        var root = Directory.CreateTempSubdirectory("desktop-sidebar-sections-");
        try
        {
            var path = Path.Combine(root.FullName, "sidebar-sections.json");
            await using (var f = await Fixture.StartAsync(path))
            {
                foreach (var label in Sections) Assert.True(Expanded(f.Model, label));
                Assert.False(File.Exists(path)); // the default is not written
                Click(f.Window, Toggle(f.Window, "RECENTS"));
                Assert.Equal((true, false, true), Saved(path));
                Click(f.Window, Toggle(f.Window, "PROJECTS"));
                Assert.Equal((true, false, false), Saved(path));
            }
            await using (var f = await Fixture.StartAsync(path))
            {
                Assert.True(Expanded(f.Model, "PINNED"));
                Assert.False(Expanded(f.Model, "RECENTS"));
                Assert.False(Expanded(f.Model, "PROJECTS"));
                Assert.Empty(Contents(f.Model, "RECENTS"));
                Assert.Empty(Contents(f.Model, "PROJECTS"));
                Assert.Equal("▸", Glyph(Toggle(f.Window, "RECENTS")).Text);
                Assert.Equal((true, false, false), Saved(path)); // restoring is not a change
                Click(f.Window, Toggle(f.Window, "PINNED"));
                Assert.Equal((false, false, false), Saved(path));
            }
            File.WriteAllText(path, "{not json");
            await using (var f = await Fixture.StartAsync(path))
                foreach (var label in Sections) Assert.True(Expanded(f.Model, label));
            Assert.Throws<ArgumentException>(() => new WorkspaceViewModel().LoadSidebarSectionFolds("sidebar-sections.json"));
        }
        finally { root.Delete(recursive: true); }

        static (bool, bool, bool) Saved(string path)
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var r = json.RootElement;
            return (r.GetProperty("PinnedExpanded").GetBoolean(), r.GetProperty("RecentsExpanded").GetBoolean(),
                r.GetProperty("ProjectsExpanded").GetBoolean());
        }
    }

    private static string Name(string label) => label[0] + label[1..].ToLowerInvariant();

    private static string Key(SidebarEntry e) => e.Chat?.Id ?? e.Label;

    private static bool Expanded(WorkspaceViewModel model, string label) =>
        !model.Sidebar.Single(e => e.SectionHeader && e.Label == label).Collapsed;

    // The rows under a section label, up to the next section label or the Archived fold.
    private static SidebarEntry[] Contents(WorkspaceViewModel model, string label) =>
        model.Sidebar.SkipWhile(e => !(e.SectionHeader && e.Label == label)).Skip(1)
            .TakeWhile(e => !e.SectionHeader && !e.ArchiveHeader).ToArray();

    private static (string, bool Collapsed)[] ProjectFolds(WorkspaceViewModel model) =>
        model.Sidebar.Where(e => e.ProjectHeader).Select(e => (e.ProjectKey!, e.Collapsed)).ToArray();

    private static Grid Header(Window window, string label) =>
        Assert.Single(SidebarSectionHeaderStyleTests.SectionHeaders(window), h => HeaderLabel(h).Text == label);

    private static TextBlock HeaderLabel(Grid header) =>
        Assert.Single(header.GetVisualDescendants().OfType<TextBlock>(), t => t.Classes.Contains("sidebar-section-label"));

    private static Border Rule(Grid header) =>
        Assert.Single(header.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("sidebar-section-rule"));

    private static Button Toggle(Window window, string label) =>
        Assert.Single(Header(window, label).GetVisualDescendants().OfType<Button>(), b => b.Name == "SidebarSectionToggle");

    private static TextBlock Glyph(Button toggle) =>
        Assert.Single(toggle.GetVisualDescendants().OfType<TextBlock>(), t => t.Classes.Contains("recap-glyph"));

    private static Border Hit(Button toggle) =>
        Assert.Single(toggle.GetVisualDescendants().OfType<Border>(), b => b.Name == "PART_Hit");

    private static Rect Rendered(Window window, Control control)
    {
        var matrix = control.TransformToVisual(window);
        Assert.True(matrix.HasValue);
        return new Rect(control.Bounds.Size).TransformToAABB(matrix.Value);
    }

    private static void Click(Window window, Control control) => ClickAt(window, InWindow(window, control).Center);

    private static void ClickAt(Window window, Point point)
    {
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Settle(window);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required MainWindow Window { get; init; }
        public required WorkspaceViewModel Model { get; init; }
        private DirectoryInfo? root;

        // Synthetic chats: two pins, twelve recents (Show more), a Desktop project with more than a
        // page (Show more), a folded Site project and one chat waiting for input.
        public static async Task<Fixture> StartAsync(string? settings = null)
        {
            var now = DateTimeOffset.UtcNow;
            List<ChatSummary> chats =
            [
                new("pin-1", "Pinned alpha", "/synthetic/api", "", now),
                new("pin-2", "Pinned beta", "/synthetic/api", "", now.AddMinutes(-1)),
                .. Enumerable.Range(0, 12).Select(i => new ChatSummary($"d-{i:00}", $"Desktop task {i:00}", "/synthetic/desktop", "", now.AddMinutes(-2 - i))),
                new("s-1", "Site notes", "/synthetic/site", "", now.AddMinutes(-30)),
                new("wait-1", "Waiting chat", "/synthetic/site", "", now.AddMinutes(-31), Paused: true),
            ];
            var root = Directory.CreateTempSubdirectory("desktop-sidebar-fold-");
            var model = new WorkspaceViewModel { LateTitleDelays = [] };
            if (settings != null) model.LoadSidebarSectionFolds(settings);
            await model.LoadAsync(new Session(chats), "fixture", CancellationToken.None);
            var navigation = new ChatNavigation(Path.Combine(root.FullName, "navigation.json"));
            var scope = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("fixture")));
            navigation.SetPinned(scope, "pin-1", true);
            navigation.SetPinned(scope, "pin-2", true);
            foreach (var i in Enumerable.Range(0, 12).Reverse()) navigation.RecordExplicitOpen(scope, $"d-{i:00}");
            await model.ConfigureNavigationAsync("fixture", navigation);
            await model.RefreshProjectsAsync();
            model.Selected = model.Chats.Single(c => c.Id == "d-00"); // reveals the Desktop project
            await model.HistoryLoaded;
            var window = new MainWindow { DataContext = model, Width = 1200, Height = 1400 };
            Palette.Apply(window, Palette.Names[0]);
            window.Show();
            Park(window);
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

    private sealed class Session(IReadOnlyList<ChatSummary> chats) : IAgentSession, IProjectSession
    {
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult(chats);

        public Task<Wire.ProjectSnapshot> GetProjectSnapshotAsync(CancellationToken token)
        {
            var snapshot = new Wire.ProjectSnapshot
            {
                Revision = 1,
                Projects =
                {
                    new Wire.ProjectSummary { Id = "p-desktop", Name = "Desktop", MemberCount = 12 },
                    new Wire.ProjectSummary { Id = "p-site", Name = "Site", MemberCount = 2 },
                },
            };
            foreach (var chat in chats.Where(c => c.Id.StartsWith("d-", StringComparison.Ordinal)))
                snapshot.Memberships.Add(new Wire.ProjectMembership { ConversationId = chat.Id, ProjectId = "p-desktop" });
            snapshot.Memberships.Add(new Wire.ProjectMembership { ConversationId = "s-1", ProjectId = "p-site" });
            snapshot.Memberships.Add(new Wire.ProjectMembership { ConversationId = "wait-1", ProjectId = "p-site" });
            return Task.FromResult(snapshot);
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
