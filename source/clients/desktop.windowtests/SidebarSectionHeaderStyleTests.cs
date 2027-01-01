using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Xunit;
using Wire = global::Agent;
using static Cercano.Desktop.WindowTests.SidebarRowHoverWindowTests;

namespace Cercano.Desktop.WindowTests;

// Left-nav option C layout with sidebar-colors option A: compact uppercase labels in one theme blue,
// followed by a fine rule in the same blue at ~38% opacity.
public sealed class SidebarSectionHeaderStyleTests
{
    [AvaloniaFact]
    public async Task PinnedAndRecentsUseCompactLabelsWithThemeRule()
    {
        await using var fixture = await SectionFixture.StartAsync(daylight: null);
        var window = fixture.Window;
        var headers = SectionHeaders(window);
        Assert.Equal(["PINNED", "RECENTS", "PROJECTS"], headers.Select(h => Label(h).Text));
        var actions = InWindow(window, Assert.Single(window.GetVisualDescendants().OfType<StackPanel>(),
            s => s.Name == "ProjectsHeadingActions" && s.IsEffectivelyVisible));

        var (blue, rule38) = (Color.Parse("#92C5FF"), Color.Parse("#6192C5FF"));
        var pane = InWindow(window, Named<Grid>(window, "ProjectsPane"));
        foreach (var header in headers)
        {
            var label = Label(header);
            Assert.Equal(11, label.FontSize);
            Assert.Equal(FontWeight.SemiBold, label.FontWeight);
            Assert.Equal(1.3, label.LetterSpacing, 3);
            Assert.Equal(blue, Assert.IsAssignableFrom<ISolidColorBrush>(label.Foreground).Color);
            Assert.Equal(label.Text, label.Text!.ToUpperInvariant());

            var rule = Assert.Single(header.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("sidebar-section-rule"));
            Assert.Equal(1, rule.Bounds.Height, 3);
            Assert.Equal(rule38, Assert.IsAssignableFrom<ISolidColorBrush>(rule.Background).Color);
            var (labelBox, ruleBox, headerBox) = (InWindow(window, label), InWindow(window, rule), InWindow(window, header));
            Assert.True(ruleBox.X >= labelBox.Right + 8, $"rule {ruleBox} must follow label {labelBox}");
            Assert.True(ruleBox.Width > 40, $"rule {ruleBox} must fill toward the right edge");
            Assert.True(ruleBox.Right <= pane.Right - 8, $"rule {ruleBox} must stay inside the pane {pane}");
            Assert.InRange(ruleBox.Center.Y, labelBox.Top, labelBox.Bottom);

            // Compact: ~10 above, nothing below, a 22 DIP band like the preview's icon row.
            var projects = label.Text == "PROJECTS";
            Assert.Equal(new Thickness(20, 10, projects ? 66 : 14, 0), header.Margin);
            Assert.InRange(headerBox.Height, 14, 23);
            if (projects)
            {
                // The rule ends just before the right-aligned icons, which sit on the label's band.
                Assert.True(actions.X - ruleBox.Right is >= 4 and <= 12,
                    $"actions {actions} rule {ruleBox} header {headerBox} label {labelBox} pane {pane} list {InWindow(window, Named<ListBox>(window, "ChatList"))}");
                Assert.InRange(labelBox.Center.Y, actions.Top, actions.Bottom);
            }
        }

        // Search and New chat keep their larger, earlier position above the section labels.
        var search = InWindow(window, Named<TextBox>(window, "ChatSearch"));
        var newChat = InWindow(window, Named<Button>(window, "SidebarNewChat"));
        var first = InWindow(window, headers[0]);
        Assert.True(search.Bottom <= newChat.Top && newChat.Bottom <= first.Top);
        Assert.Equal(14, window.FindControl<TextBox>("ChatSearch")!.FontSize);
        Assert.Equal(13, Named<Button>(window, "SidebarNewChat").FontSize);
        // Project group headers keep their gold semibold names, unaffected by the section style.
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(),
            t => t.Classes.Contains("project-name") && t.Classes.Contains("sidebar-section-label"));
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LabelsAndRuleUseOneBlueForTheActiveTheme(bool daylight)
    {
        await using var fixture = await SectionFixture.StartAsync(daylight);
        AssertSectionBlue(fixture.Window, daylight);
    }

    [AvaloniaFact]
    public async Task SwitchingThemesSwapsTheSectionBlue()
    {
        await using var fixture = await SectionFixture.StartAsync(daylight: null);
        var window = fixture.Window;
        foreach (var name in Palette.Names)
        {
            Palette.Apply(window, name);
            Settle(window);
            AssertSectionBlue(window, name is "daylight" or "meadow" or "dawnwave");
        }
    }

    private static void AssertSectionBlue(Window window, bool light)
    {
        var blue = Color.Parse(light ? "#205A9D" : "#92C5FF");
        var sidebar = Assert.IsAssignableFrom<ISolidColorBrush>(window.FindResource("Sidebar")).Color;
        // Labels keep at least WCAG AA small-text contrast against the sidebar.
        Assert.True(Contrast(blue, sidebar) >= 4.5, $"{blue} on {sidebar}: {Contrast(blue, sidebar):F2}");
        foreach (var header in SectionHeaders(window))
        {
            Assert.Equal(blue, Assert.IsAssignableFrom<ISolidColorBrush>(Label(header).Foreground).Color);
            var rule = Assert.IsAssignableFrom<ISolidColorBrush>(
                header.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("sidebar-section-rule")).Background).Color;
            Assert.Equal((blue.R, blue.G, blue.B), (rule.R, rule.G, rule.B));
            Assert.InRange(rule.A / 255.0 * Assert.IsAssignableFrom<ISolidColorBrush>(Label(header).Foreground).Opacity, 0.36, 0.40);
        }
    }

    private static double Contrast(Color a, Color b)
    {
        static double L(Color c)
        {
            static double Ch(byte v) { var x = v / 255.0; return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
            return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
        }
        var (x, y) = (L(a), L(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    internal static Grid[] SectionHeaders(Window window) =>
        Named<Grid>(window, "ProjectsPane").GetVisualDescendants().OfType<Grid>()
            .Where(g => g.Classes.Contains("sidebar-section") && g.IsEffectivelyVisible).ToArray();

    private static TextBlock Label(Grid header) =>
        Assert.Single(header.GetVisualDescendants().OfType<TextBlock>(), t => t.Classes.Contains("sidebar-section-label"));

    internal sealed class SectionFixture : IAsyncDisposable
    {
        public required MainWindow Window { get; init; }
        private DirectoryInfo? root;

        // Synthetic chats only; navigation and appearance files live in a temporary directory.
        public static async Task<SectionFixture> StartAsync(bool? daylight, double width = 1440, double height = 860)
        {
            var now = DateTimeOffset.UtcNow;
            List<ChatSummary> chats =
            [
                new("pin-1", "Desktop release checklist", "/synthetic/desktop", "", now),
                new("pin-2", "API design notes", "/synthetic/api", "", now.AddMinutes(-2)),
                new("rec-1", "Sidebar design options", "/synthetic/desktop", "", now.AddMinutes(-4)),
                new("rec-2", "Fix restart on macOS", "/synthetic/desktop", "", now.AddMinutes(-6)),
                new("rec-3", "Review settings layout", "/synthetic/site", "", now.AddMinutes(-8)),
            ];
            var root = Directory.CreateTempSubdirectory("desktop-sidebar-section-");
            var model = new WorkspaceViewModel { LateTitleDelays = [] };
            await model.LoadAsync(new Session(chats), "fixture", CancellationToken.None);
            var navigation = new ChatNavigation(Path.Combine(root.FullName, "navigation.json"));
            var scope = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("fixture")));
            navigation.SetPinned(scope, "pin-1", true);
            navigation.SetPinned(scope, "pin-2", true);
            foreach (var id in new[] { "rec-3", "rec-2", "rec-1" }) navigation.RecordExplicitOpen(scope, id);
            await model.ConfigureNavigationAsync("fixture", navigation);
            await model.RefreshProjectsAsync();
            model.Selected = model.Chats.Single(c => c.Id == "rec-1");
            await model.HistoryLoaded;
            var window = new MainWindow { DataContext = model, Width = width, Height = height };
            if (daylight is { } day)
                window.LoadAppearance(Path.Combine(root.FullName, "appearance.json"), daylight: day,
                    customThemes: new CustomThemes(root.CreateSubdirectory("themes").FullName));
            else Palette.Apply(window, Palette.Names[0]);
            window.Show();
            Park(window);
            Settle(window);
            return new() { Window = window, root = root };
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

        public Task<Wire.ProjectSnapshot> GetProjectSnapshotAsync(CancellationToken token) =>
            Task.FromResult(new Wire.ProjectSnapshot
            {
                Revision = 1,
                Projects =
                {
                    new Wire.ProjectSummary { Id = "p-desktop", Name = "Desktop", MemberCount = 2 },
                    new Wire.ProjectSummary { Id = "p-site", Name = "Site", MemberCount = 1 },
                },
                Memberships =
                {
                    new Wire.ProjectMembership { ConversationId = "rec-1", ProjectId = "p-desktop" },
                    new Wire.ProjectMembership { ConversationId = "rec-2", ProjectId = "p-desktop" },
                    new Wire.ProjectMembership { ConversationId = "rec-3", ProjectId = "p-site" },
                },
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
