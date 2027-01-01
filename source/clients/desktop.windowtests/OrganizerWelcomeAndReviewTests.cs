using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// The first-time welcome (opens the scope step once per agent, never over something else), the
// collapsed Advanced options, and the review's rows, menus, focus and narrow layout. Reuses the
// OrganizerEditingTests fixture: synthetic chats, in-memory store, isolated HOME.
public sealed partial class OrganizerEditingTests
{
    private const string Welcome = "Welcome to Cercano Desktop. We found 7 unfiled chats. Cercano can group chats from the command line " +
        "into projects in the sidebar so they’re easier to find. You can skip this and choose Organize projects from the sidebar anytime.";

    private static RawInputModifiers Primary => OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WelcomeOpensScopeOnceAndSkipOrEscapeDismissesItForGood(bool escape)
    {
        await using var f = await Fixture.StartAsync(welcome: true);
        var w = f.Window;
        await WaitAsync(w, () => w.ProjectOrganizerOpen);
        Assert.Equal(OrganizerStep.Scope, f.Model.OrganizerStep);
        Assert.Contains(Welcome, OverlayTexts(w));
        Assert.Contains(OverlayTexts(w), t => t.Contains("never reads transcripts or files"));
        Assert.Contains(OverlayTexts(w), t => t.Contains("Nothing changes until you choose Apply"));
        Assert.False(f.Model.ShowOrganizerInvitation);
        Assert.True(File.Exists(f.InvitationPath)); // remembered as soon as it was shown
        await WaitAsync(w, () => Focused(w)?.Tag as string == "organizer-card");
        AssertTabCycles(w);

        if (escape) Press(w, PhysicalKey.Escape);
        else Click(w, OverlayButtons(w).Single(b => AutomationProperties.GetName(b) == "Skip"));
        Assert.False(w.ProjectOrganizerOpen);
        await f.Model.RefreshMetadataAsync();
        Settle(w);
        Assert.False(w.ProjectOrganizerOpen);
        Assert.Empty(f.Session.Requests);
        Assert.Equal(0, f.Store.Applies);

        OpenFromEntry(f); // the manual entry remains, without the welcome
        Assert.DoesNotContain(OverlayTexts(w), t => t.StartsWith("Welcome to"));
        Assert.Contains(OverlayButtons(w), b => AutomationProperties.GetName(b) == "Cancel");
    }

    [AvaloniaFact]
    public async Task StrayEnterOrSpaceOnTheWelcomeStartsNothing()
    {
        await using var f = await Fixture.StartAsync(welcome: true);
        var w = f.Window;
        await WaitAsync(w, () => Focused(w)?.Tag as string == "organizer-card");
        Press(w, PhysicalKey.Enter);
        Press(w, PhysicalKey.Space);
        Assert.True(w.ProjectOrganizerOpen);
        Assert.Equal(OrganizerStep.Scope, f.Model.OrganizerStep);
        Assert.Empty(f.Session.Requests);
    }

    [AvaloniaFact]
    public async Task WelcomeWaitsForHelpToCloseThenOpens()
    {
        await using var f = await Fixture.StartAsync(welcome: true, prepare: w => w.FindControl<Panel>("HelpOverlay")!.IsVisible = true);
        await StaysClosedAsync(f);
        Press(f.Window, PhysicalKey.Escape);
        await WaitAsync(f.Window, () => f.Window.ProjectOrganizerOpen);
        Assert.Contains(Welcome, OverlayTexts(f.Window));
    }

    [AvaloniaFact]
    public async Task WelcomeWaitsForAnOwnedDialogToClose()
    {
        var dialog = new Window { Width = 200, Height = 100 };
        await using var f = await Fixture.StartAsync(welcome: true, prepare: w => w.Opened += (_, _) => _ = dialog.ShowDialog(w));
        await StaysClosedAsync(f);
        dialog.Close();
        await WaitAsync(f.Window, () => f.Window.ProjectOrganizerOpen);
    }

    private static async Task StaysClosedAsync(Fixture f)
    {
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(60);
            Settle(f.Window);
            Assert.False(f.Window.ProjectOrganizerOpen);
        }
        Assert.True(f.Model.ShowOrganizerInvitation); // not used up while it waits
        Assert.False(File.Exists(f.InvitationPath));
    }

    [AvaloniaFact]
    public async Task HelpSettingsAndFindDoNotOpenUnderTheOrganizer()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        OpenFromEntry(f);
        Press(w, PhysicalKey.F1);
        Press(w, PhysicalKey.Comma, Primary);
        Press(w, PhysicalKey.F, Primary);
        Assert.False(w.FindControl<Panel>("HelpOverlay")!.IsVisible);
        Assert.False(w.FindControl<Grid>("SettingsRoot")!.IsVisible);
        Assert.False(w.FindControl<Control>("FindBar")!.IsVisible);
        Assert.True(w.ProjectOrganizerOpen);
        Press(w, PhysicalKey.Escape);
        Press(w, PhysicalKey.F1);
        Assert.True(w.FindControl<Panel>("HelpOverlay")!.IsVisible); // available again afterwards
    }

    [AvaloniaFact]
    public async Task ReviewRowsShowCountKindAndUnfiledOutcome()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        var texts = OverlayTexts(w);
        Assert.Contains("1 suggested addition", texts);
        Assert.Contains("New · 3 chats", texts);
        Assert.Contains("New · 2 chats", texts);
        Assert.Contains("Cercano could not place these chats. They stay unfiled unless you move them.", texts);
        Assert.DoesNotContain(texts, t => t.StartsWith("Invoice export")); // chat lists start folded
        Assert.Equal([MoveAll, "Exclude"], Items(OpenButtonMenu(w, "more:existing:p-docs")).Select(i => (string)i.Header!).ToArray());
    }

    [AvaloniaFact]
    public async Task RenameEnterKeepsEscapeRestoresAndFocusReturnsToTheRow()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        var billing = f.Model.OrganizerReview!.NewGroups.Single(g => g.Name == "Billing");
        Rename(w, billing.Key, "Finance");
        Press(w, PhysicalKey.Enter);
        Assert.False(OverlayTagged(w, $"name:{billing.Key}"));
        Assert.Contains("Finance", OverlayTexts(w));
        await WaitAsync(w, () => Focused(w)?.Tag as string == $"more:{billing.Key}");

        Rename(w, billing.Key, "Oops");
        Press(w, PhysicalKey.Escape);
        Assert.True(w.ProjectOrganizerOpen);
        Assert.Equal("Finance", billing.Name);
        await WaitAsync(w, () => Focused(w)?.Tag as string == $"more:{billing.Key}");
    }

    [AvaloniaFact]
    public async Task FocusStaysNearbyAfterMenuActions()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        var (billing, infra) = (f.Model.OrganizerReview!.NewGroups.First().Key, f.Model.OrganizerReview!.NewGroups.Last().Key);
        Pick(w, $"more:{billing}", "Exclude");
        await WaitAsync(w, () => Focused(w)?.Tag as string == $"more:{billing}");
        Pick(w, $"more:{billing}", "Include");
        Press(w, Tagged<Button>(w, $"expand:{billing}"), PhysicalKey.Enter);
        Pick(w, "move:b1", "Leave unfiled");
        await WaitAsync(w, () => Focused(w)?.Tag as string == "move:b2"); // the next chat in the list
        Activate(Items(MoveAllMenu(OpenButtonMenu(w, $"more:{billing}"))).Single(i => (string?)i.Header == "Infra (new)"));
        await WaitAsync(w, () => Focused(w)?.Tag as string == $"more:{infra}");
    }

    // 30 + 1 + 1: a large new project, one chat for an existing project and one that needs review.
    [AvaloniaFact]
    public async Task ThirtyNewOneExistingAndOneNeedsReviewApplyExactly()
    {
        var ids = Enumerable.Range(1, 32).Select(i => $"c{i:00}").ToArray();
        await using var f = await Fixture.StartAsync(welcome: true,
            chats: ids.Select((id, i) => new ChatSummary(id, $"Synthetic {id}", "/work/repo", "", Now.AddMinutes(-i))).ToArray());
        var w = f.Window;
        f.Session.Answer = new(0, [new("p-docs", [ids[30]])], [new("Platform", ids[..30])], [ids[31]]);
        await WaitAsync(w, () => w.ProjectOrganizerOpen);
        Assert.Contains(OverlayTexts(w), t => t.Contains("We found 32 unfiled chats."));
        Click(w, Tagged<Button>(w, "organizer-analyze"));
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Review);
        var texts = OverlayTexts(w);
        Assert.Contains("New · 30 chats", texts);
        Assert.Contains("1 suggested addition", texts);
        Assert.Contains("Needs review (1)", texts);
        Assert.Equal("31 chats would move; 1 chat would stay unfiled.", Summary(w));
        // Expanding the long list keeps the summary and actions in view, and focus on its row.
        Press(w, Tagged<Button>(w, "expand:new:1"), PhysicalKey.Enter);
        Assert.Equal(32 - 1, OverlayButtons(w).Count(b => (b.Tag as string)?.StartsWith("move:") == true));
        await WaitAsync(w, () => Focused(w)?.Tag as string == "expand:new:1");
        Click(w, Tagged<Button>(w, "organizer-continue"));
        Assert.Contains("Move 31 chats", OverlayTexts(w));
        Click(w, Tagged<Button>(w, "organizer-apply"));
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Closed);
        Assert.Equal(1, f.Store.Applies);
        Assert.Equal(31, Assert.Single(f.Session.Mutations).Batch.Moves.Count);
        Assert.Equal("p-docs", f.Store.ProjectOf(ids[30]));
        Assert.Null(f.Store.ProjectOf(ids[31]));
    }

    [AvaloniaFact]
    public async Task WelcomeUsesTheSingularForOneChat()
    {
        await using var f = await Fixture.StartAsync(welcome: true, chats: [new("only", "Only chat", "/work/repo", "", Now)]);
        await WaitAsync(f.Window, () => f.Window.ProjectOrganizerOpen);
        Assert.Contains(OverlayTexts(f.Window), t => t.Contains("We found 1 unfiled chat. "));
    }

    // 200% zoom in the smallest window: everything fits the width and the actions stay in view.
    [AvaloniaFact]
    public async Task ReviewFitsTheSmallestWindowAtFullZoom()
    {
        await using var f = await Fixture.StartAsync(width: 800, height: 650);
        var w = f.Window;
        w.OpenProjectOrganizer(); // the sidebar is folded at this width
        for (var i = 0; i < 10; i++) Press(w, PhysicalKey.Equal, Primary);
        Press(w, Tagged<Button>(w, "organizer-analyze"), PhysicalKey.Enter);
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Review);
        var billing = f.Model.OrganizerReview!.NewGroups.First().Key;
        Press(w, Tagged<Button>(w, $"expand:{billing}"), PhysicalKey.Enter);
        Rename(w, billing, "Finance");
        foreach (var b in OverlayButtons(w).Where(b => b.Tag is string))
        {
            var left = b.TranslatePoint(default, w)!.Value.X;
            var right = b.TranslatePoint(new Point(b.Bounds.Width, 0), w)!.Value.X;
            Assert.True(left >= 0 && right <= 800, $"{b.Tag}: {left}-{right}");
        }
        foreach (var tag in new[] { "organizer-back", "organizer-cancel", "organizer-continue" })
        {
            var b = Tagged<Button>(w, tag);
            Assert.True(b.TranslatePoint(new Point(0, b.Bounds.Height), w)!.Value.Y <= 650, tag);
        }
        var scroll = w.ProjectOrganizerOverlay!.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Content is ContentControl);
        Assert.True(scroll.Bounds.Height >= 60, $"only {scroll.Bounds.Height} left for the review");
        Assert.True(Tagged<TextBox>(w, $"name:{billing}").Bounds.Width >= 100);
    }
}
