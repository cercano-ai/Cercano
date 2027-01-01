using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Review suggestions lists every existing project, including those with no suggested chats, and a whole
// suggested group can move to any of them. Empty rows are display only: never a group, never applied.
public sealed partial class OrganizerEditingTests
{
    private const string MoveAll = "Move all chats to…";
    private const string NoAdditions = "No suggested additions";

    [AvaloniaFact]
    public async Task EveryExistingProjectIsListedWithSuggestedAdditionsAndEmptyRowsHaveNoActions()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        var texts = OverlayTexts(w);
        // Docs already holds one chat and Ops none: only the suggestion is counted.
        Assert.Contains("1 suggested addition", texts);
        Assert.Equal(["Ops", NoAdditions], RowTexts(w, "p-ops"));
        Assert.Contains(texts, t => t.Contains("Only the chats listed here move. Chats already in your projects stay where they are."));
        Assert.DoesNotContain(texts, t => t.Contains("merge", StringComparison.OrdinalIgnoreCase));
        // Existing projects, then New projects, then Needs review.
        var order = new[] { "Existing projects", "Docs", "Ops", "New projects", "Billing", "Infra", "Needs review (1)" };
        Assert.Equal(order, texts.Where(order.Contains));
        Assert.Empty(EmptyRow(w, "p-ops").GetVisualDescendants().OfType<Button>());
        Assert.False(OverlayTagged(w, "more:existing:p-ops"));
        Assert.False(OverlayTagged(w, "expand:existing:p-ops"));

        // Display only: not a group, not counted, not confirmed and not applied.
        Assert.Null(f.Model.OrganizerReview!.Group("existing:p-ops"));
        Assert.Equal("6 chats would move; 1 chat would stay unfiled.", Summary(w));
        Press(w, Tagged<Button>(w, "organizer-continue"), PhysicalKey.Enter);
        Assert.DoesNotContain(OverlayTexts(w), t => t.Contains("Ops"));
        Press(w, Tagged<Button>(w, "organizer-apply"), PhysicalKey.Enter);
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Closed);
        Assert.DoesNotContain(Assert.Single(f.Session.Mutations).Batch.Moves, m => m.ProjectId == "p-ops");
    }

    [AvaloniaFact]
    public async Task AWholeGroupMovesToAnEmptyExistingProjectAndOnlyProposedChatsAreApplied()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        var review = f.Model.OrganizerReview!;
        var billing = review.NewGroups.Single(g => g.Name == "Billing").Key;
        var menu = MoveAllMenu(OpenButtonMenu(w, $"more:{billing}"));
        Assert.Equal(["Docs", "Infra (new)", "Ops"], Items(menu).Select(i => (string)i.Header!));
        Activate(Items(menu).Single(i => (string?)i.Header == "Ops"));
        await WaitAsync(w, () => Focused(w)?.Tag as string == "more:existing:p-ops");
        Assert.Null(review.Group(billing));
        Assert.Equal(["b1", "b2", "b3"], review.Group("existing:p-ops")!.Chats);
        Assert.Contains("3 suggested additions", OverlayTexts(w));
        Assert.DoesNotContain(NoAdditions, OverlayTexts(w));

        // An existing group's suggestions can move on too; its row stays, without actions.
        menu = MoveAllMenu(OpenButtonMenu(w, "more:existing:p-docs"));
        Assert.Equal("Moves only the 1 chat suggested here. Chats already in Docs stay there.", AutomationProperties.GetHelpText(menu));
        Assert.Equal(["Ops", "Infra (new)"], Items(menu).Select(i => (string)i.Header!)); // each project once
        Activate(Items(menu).Single(i => (string?)i.Header == "Ops"));
        Settle(w);
        Assert.Equal(["Docs", NoAdditions], RowTexts(w, "p-docs"));
        Assert.False(OverlayTagged(w, "more:existing:p-docs"));

        // Back keeps the edits.
        Press(w, Tagged<Button>(w, "organizer-back"), PhysicalKey.Enter);
        Press(w, Tagged<Button>(w, "organizer-resume"), PhysicalKey.Enter);
        Assert.Contains("4 suggested additions", OverlayTexts(w));
        Assert.Equal("6 chats would move; 1 chat would stay unfiled.", Summary(w));
        Press(w, Tagged<Button>(w, "organizer-continue"), PhysicalKey.Enter);
        Assert.Contains("• Ops: 4 chats", OverlayTexts(w));
        Press(w, Tagged<Button>(w, "organizer-apply"), PhysicalKey.Enter);
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Closed);
        var batch = Assert.Single(f.Session.Mutations).Batch;
        Assert.Equal(["b1", "b2", "b3", "d1"], batch.Moves.Where(m => m.ProjectId == "p-ops").Select(m => m.ConversationId).Order());
        Assert.Equal("Infra", Assert.Single(batch.NewProjects).Name);
        Assert.Equal("p-docs", f.Store.ProjectOf("f1")); // the chat already in Docs stayed
    }

    [AvaloniaFact]
    public async Task OneChatMovesToAnEmptyProjectFromTheFolderAndBackLeavesTheRowEmpty()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        AssertIcon(Tagged<Button>(w, "move:n1"), "Move Misc question to…", "Move chat to…");
        Assert.Single(Labels(w, "move:n1"), l => l == "Ops");
        Pick(w, "move:n1", "Ops");
        Assert.Equal(["n1"], f.Model.OrganizerReview!.Group("existing:p-ops")!.Chats);
        Press(w, Tagged<Button>(w, "expand:existing:p-ops"), PhysicalKey.Enter);
        Pick(w, "move:n1", "Needs review");
        Assert.Equal(["Ops", NoAdditions], RowTexts(w, "p-ops"));
        Assert.Equal(["n1"], f.Model.OrganizerReview!.NeedsReview);

        // Cancelling a new project leaves the empty rows and the review as they were.
        var before = State(f.Model.OrganizerReview!);
        CloseWith(await OpenCreateAsync(f, "n1"), PhysicalKey.Escape);
        await WaitAsync(w, () => w.OwnedWindows.Count == 0);
        Assert.Equal(before, State(f.Model.OrganizerReview!));
        Assert.Equal(["Ops", NoAdditions], RowTexts(w, "p-ops"));
        Assert.Empty(f.Session.Mutations);
    }

    [AvaloniaFact]
    public async Task ProjectsAreReadOnlyWhenMatchingWasOffOrTheAgentGaveNoReference()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        OpenFromEntry(f);
        Press(w, Tagged<Button>(w, "scope-advanced"), PhysicalKey.Enter);
        Toggle(w, "scope-existing");
        Click(w, Tagged<Button>(w, "organizer-analyze"));
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Review);
        Assert.Contains("Shown for reference. Matching existing projects was off for this analysis, so chats cannot move here.", OverlayTexts(w));
        Assert.Equal(["Docs", NoAdditions], RowTexts(w, "p-docs"));
        Assert.Equal(["Ops", NoAdditions], RowTexts(w, "p-ops"));
        var infra = f.Model.OrganizerReview!.NewGroups.Last().Key;
        Assert.Equal(["Billing (new)"], Items(MoveAllMenu(OpenButtonMenu(w, $"more:{infra}"))).Select(i => (string)i.Header!));
        Tagged<Button>(w, $"more:{infra}").ContextMenu!.Close();
        Assert.DoesNotContain("Ops", Labels(w, "move:n1"));
        Press(w, PhysicalKey.Escape);

        // The agent knows Docs but gave no reference for Ops.
        var chats = new[] { "d1", "b1" };
        f.Session.Answer = new(4, [new("p-docs", ["d1"])], [new("Billing", ["b1"])], [], false, new OrganizerApplyBinding("or_1", 4,
            DateTimeOffset.MaxValue, chats.ToDictionary(c => c), new Dictionary<string, string> { ["p-docs"] = "p1" },
            new Dictionary<string, OrganizerCandidateInfo>()));
        await ReviewAsync(f);
        Assert.Equal(["Ops", NoAdditions, "Not in this analysis. Analyze again to move chats here."], RowTexts(w, "p-ops"));
        var billing = f.Model.OrganizerReview!.NewGroups.Single().Key;
        Assert.Equal(["Docs"], Items(MoveAllMenu(OpenButtonMenu(w, $"more:{billing}"))).Select(i => (string)i.Header!));
    }

    [AvaloniaTheory, MemberData(nameof(Themes))]
    public async Task EmptyProjectRowsPaintOnlyThemeColors(string theme)
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        Palette.Apply(w, theme);
        await ReviewAsync(f);
        Assert.Empty(OffPalette(w, EmptyRow(w, "p-ops"), "empty row"));
    }

    private static Control EmptyRow(Window w, string project) => Tagged<Control>(w, $"project:{project}");

    private static string[] RowTexts(Window w, string project) =>
        EmptyRow(w, project).GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text!).ToArray();

    private static MenuItem MoveAllMenu(ContextMenu menu)
    {
        var all = Items(menu).Single(i => (string?)i.Header == MoveAll);
        all.IsSubMenuOpen = true;
        Settle(all);
        return all;
    }
}
