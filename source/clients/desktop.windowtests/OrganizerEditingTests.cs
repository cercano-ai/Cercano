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
using Wire = global::Agent;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Phase 5 items 2-4 in the real window: editing the organizer review. Keyboard navigation, the
// per-run scope reset, rename, moving one chat or a whole group, excluding a group, Needs review, the exact
// preview and confirmation counts, Back, a failed Apply keeping the review, a stale refresh, and a
// second Apply while one is in flight. A synthetic session (fake chats, in-memory project store,
// scripted analysis), a temporary navigation file and an isolated HOME only; no agent or user data.
// Context switching, the invitation, the wire contract and the end-to-end Undo run are covered by
// OrganizerContextTests, OrganizerInvitationWindowTests, OrganizerApplyWireTests and
// OrganizerEndToEndWindowTests.
public sealed partial class OrganizerEditingTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly ChatSummary[] Chats =
    [
        new("f1", "Filed docs", "/work/docs", "", Now),
        new("b1", "Invoice export", "/work/billing", "", Now.AddMinutes(-1)),
        new("b2", "Refund rules", "/work/billing", "", Now.AddMinutes(-2)),
        new("b3", "Tax rounding", "/work/billing", "", Now.AddMinutes(-3)),
        new("i1", "Terraform drift", "/work/infra", "", Now.AddMinutes(-4)),
        new("i2", "CI cache", "/work/infra", "", Now.AddMinutes(-5)),
        new("d1", "API guide", "/work/docs", "", Now.AddMinutes(-6)),
        new("n1", "Misc question", "/work/scratch", "", Now.AddMinutes(-7)),
        new("arch", "Old invoices", "/work/billing", "", Now.AddDays(-30), Archived: true),
    ];

    // ---- keyboard navigation ----

    [AvaloniaFact]
    public async Task KeyboardAloneReachesApplyAndTabStaysInsideTheCard()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        var entry = OpenFromEntry(f);
        Assert.Equal("organizer-analyze", Focused(w)?.Tag);
        AssertTabCycles(w);

        Assert.True(Tagged<Button>(w, "organizer-analyze").Focus(NavigationMethod.Tab));
        Press(w, PhysicalKey.Enter);
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Review);
        await WaitAsync(w, () => Focused(w)?.Tag as string == "expand:existing:p-docs"); // first group gets focus
        AssertTabCycles(w);

        Assert.True(Tagged<Button>(w, "organizer-continue").Focus(NavigationMethod.Tab));
        Press(w, PhysicalKey.Enter);
        Assert.Equal(OrganizerStep.Confirm, f.Model.OrganizerStep);
        await WaitAsync(w, () => Focused(w)?.Tag as string == "organizer-apply");
        AssertTabCycles(w);

        Assert.True(Tagged<Button>(w, "organizer-apply").Focus(NavigationMethod.Tab));
        Press(w, PhysicalKey.Enter);
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Closed);
        Assert.False(w.ProjectOrganizerOpen);
        Assert.Equal(1, f.Store.Applies);
        // Focus returns to the opener. It is a PROJECTS heading action, so Apply's sidebar republish may re-realize it.
        await WaitAsync(w, () => Focused(w) is Button { Name: "SidebarOrganizeProjects" });
        Assert.Equal(entry.Name, Focused(w)!.Name);
    }

    // ---- scope ----

    [AvaloniaFact]
    public async Task ScopeChoicesApplyToOneRunAndResetWhenReopened()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        OpenFromEntry(f);
        Assert.Contains("7 unfiled chats are in scope.", OverlayTexts(w));

        Press(w, Tagged<Button>(w, "scope-advanced"), PhysicalKey.Enter);
        Toggle(w, "scope-archived");
        Toggle(w, "scope-recaps");
        Assert.Equal(new OrganizerScope(IncludeArchived: true, IncludeRecaps: true), f.Model.OrganizerScope);
        Assert.Contains("8 unfiled chats are in scope.", OverlayTexts(w));

        // Neither kind of suggestion: Analyze is disabled and the card says why.
        Toggle(w, "scope-existing");
        Toggle(w, "scope-new");
        Assert.False(Tagged<Button>(w, "organizer-analyze").IsEnabled);
        Assert.Contains("Choose at least one kind of suggestion.", OverlayTexts(w));
        Toggle(w, "scope-new");

        Click(w, Tagged<Button>(w, "organizer-analyze"));
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Review);
        var sent = Assert.Single(f.Session.Requests);
        Assert.Equal(new OrganizerScope(SuggestNew: true, MatchExisting: false, IncludeArchived: true, IncludeRecaps: true), sent.Scope);
        Assert.Equal(4, sent.ExpectedRevision);
        Assert.Contains("arch", f.Model.OrganizerReview!.AllChats);

        Press(w, PhysicalKey.Escape);
        Assert.False(w.ProjectOrganizerOpen);
        OpenFromEntry(f);
        Assert.Equal(new OrganizerScope(), f.Model.OrganizerScope); // archived and recaps are off again
        Assert.DoesNotContain(OverlayTexts(w), t => t == "Include archived chats"); // Advanced is collapsed again
        Press(w, Tagged<Button>(w, "scope-advanced"), PhysicalKey.Enter);
        Assert.False(Tagged<ToggleSwitch>(w, "scope-archived").IsChecked);
        Assert.False(Tagged<ToggleSwitch>(w, "scope-recaps").IsChecked);
        Assert.True(Tagged<ToggleSwitch>(w, "scope-existing").IsChecked);
        Assert.Contains("7 unfiled chats are in scope.", OverlayTexts(w));
        Assert.DoesNotContain(OverlayButtons(w), b => b.Tag as string == "organizer-resume"); // no review kept across runs
        Assert.Equal(0, f.Store.Applies);
    }

    // ---- rename, move all, move one, exclusion, exact counts ----

    [AvaloniaFact]
    public async Task RenameMoveAllMoveOneAndExcludeProduceTheExactPreviewAndBatch()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        Assert.Equal("6 chats would move; 1 chat would stay unfiled.", Summary(w));

        // Rename: invalid names block Continue with a reason, a valid one is kept.
        var billing = f.Model.OrganizerReview!.NewGroups.Single(g => g.Name == "Billing");
        Rename(w, billing.Key, "docs");
        Assert.Equal("A project named “docs” already exists. Move the chats there or choose another name.", Summary(w));
        Assert.False(Tagged<Button>(w, "organizer-continue").IsEnabled);
        Rename(w, billing.Key, "");
        Assert.Equal("Name every new project.", Summary(w));
        Assert.False(Tagged<Button>(w, "organizer-continue").IsEnabled);
        var infra = f.Model.OrganizerReview!.NewGroups.Single(g => g.Name == "Infra");
        Rename(w, billing.Key, " infra ");
        Assert.Equal("Two new projects are named “infra”. Rename one, or move all chats from one to the other.", Summary(w));
        Rename(w, billing.Key, "Finance");
        Assert.Equal("6 chats would move; 1 chat would stay unfiled.", Summary(w));
        Assert.Equal("Finance", billing.Name);

        // Move all Infra chats to Finance from the keyboard.
        var menu = MoveAllMenu(OpenButtonMenu(w, $"more:{infra.Key}"));
        // Renaming skips the redraw to keep focus in the name box; the menu still shows the new name
        // because its labels are read from the review when it opens.
        Assert.Equal(["Docs", "Finance (new)", "Ops"], Items(menu).Select(i => AutomationProperties.GetName(i)!).ToArray());
        Assert.Equal(["Docs", "Finance (new)", "Ops"], Items(menu).Select(i => (string)i.Header!).ToArray());
        Activate(Items(menu).Single(i => AutomationProperties.GetName(i) == "Finance (new)"));
        Settle(w);
        var review = f.Model.OrganizerReview!;
        Assert.Null(review.Group(infra.Key));
        Assert.Equal(["b1", "b2", "b3", "i1", "i2"], review.Group(billing.Key)!.Chats);
        Assert.Equal("6 chats would move; 1 chat would stay unfiled.", Summary(w));

        // Move one chat to an existing project the model did not suggest.
        Press(w, Tagged<Button>(w, $"expand:{billing.Key}"), PhysicalKey.Enter);
        var move = OpenButtonMenu(w, "move:b1");
        Assert.Equal(["Docs", "Ops", "Needs review", "Leave unfiled"], Items(move).Select(i => AutomationProperties.GetName(i)).ToArray());
        Activate(Items(move).Single(i => AutomationProperties.GetName(i) == "Ops"));
        Settle(w);
        Assert.Equal("existing:p-ops", review.PlaceOf("b1"));
        Assert.Equal("6 chats would move; 1 chat would stay unfiled.", Summary(w));

        // Exclude Docs: its chat stays in the list but is left unfiled.
        Pick(w, "more:existing:p-docs", "Exclude");
        Assert.False(review.Group("existing:p-docs")!.Included);
        Assert.Equal("5 chats would move; 2 chats would stay unfiled.", Summary(w));

        Press(w, Tagged<Button>(w, "organizer-continue"), PhysicalKey.Enter);
        Assert.Equal(OrganizerStep.Confirm, f.Model.OrganizerStep);
        var confirm = OverlayTexts(w);
        Assert.Contains("Create 1 project", confirm);
        Assert.Contains("• Finance", confirm);
        Assert.Contains("Move 5 chats", confirm);
        Assert.Contains("• Ops: 1 chat", confirm);
        Assert.Contains("• Finance (new): 4 chats", confirm);
        Assert.Contains("Needs review: 1 chat. Excluded: 1 chat. In total 2 chats stay unfiled.", confirm);
        Assert.DoesNotContain(confirm, t => t.Contains("Docs", StringComparison.Ordinal));

        Click(w, Tagged<Button>(w, "organizer-apply"));
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Closed);
        var batch = Assert.Single(f.Session.Mutations).Batch;
        Assert.Equal("Finance", Assert.Single(batch.NewProjects).Name);
        Assert.Equal(["b1→p-ops", "b2→new-1", "b3→new-1", "i1→new-1", "i2→new-1"],
            batch.Moves.Select(m => $"{m.ConversationId}→{(m.ProjectId.Length != 0 ? m.ProjectId : m.NewProjectKey)}").ToArray());
        Assert.Equal(1, f.Store.Applies);
        Assert.Null(f.Store.ProjectOf("d1"));
        Assert.Null(f.Store.ProjectOf("n1"));
        Assert.StartsWith("Filed 5 chats.", f.Model.Status);
    }

    // ---- Needs review ----

    [AvaloniaFact]
    public async Task NeedsReviewChatsStayUnfiledUntilMovedAndEmptyGroupsDisappear()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        var review = f.Model.OrganizerReview!;
        Assert.Contains("Needs review (1)", OverlayTexts(w));
        Assert.Equal(["n1"], review.NeedsReview);

        var billing = review.NewGroups.Single(g => g.Name == "Billing");
        Activate(Items(OpenButtonMenu(w, "move:n1")).Single(i => AutomationProperties.GetName(i) == "Billing (new)"));
        Settle(w);
        Assert.Empty(review.NeedsReview);
        Assert.DoesNotContain(OverlayTexts(w), t => t.StartsWith("Needs review", StringComparison.Ordinal));
        Assert.Equal("7 chats would move; 0 chats would stay unfiled.", Summary(w));

        Press(w, Tagged<Button>(w, $"expand:{billing.Key}"), PhysicalKey.Enter);
        Activate(Items(OpenButtonMenu(w, "move:n1")).Single(i => AutomationProperties.GetName(i) == "Needs review"));
        Settle(w);
        Assert.Contains("Needs review (1)", OverlayTexts(w));
        Activate(Items(OpenButtonMenu(w, "move:n1")).Single(i => AutomationProperties.GetName(i) == "Leave unfiled"));
        Settle(w);
        Assert.Contains("Left unfiled (1)", OverlayTexts(w));
        Assert.Equal("6 chats would move; 1 chat would stay unfiled.", Summary(w));

        // Moving both Infra chats out removes the suggested project entirely.
        var infra = review.NewGroups.Single(g => g.Name == "Infra");
        Press(w, Tagged<Button>(w, $"expand:{infra.Key}"), PhysicalKey.Enter);
        foreach (var chat in new[] { "i1", "i2" })
        {
            Activate(Items(OpenButtonMenu(w, $"move:{chat}")).Single(i => AutomationProperties.GetName(i) == "Needs review"));
            Settle(w);
        }
        Assert.Null(review.Group(infra.Key));
        Assert.DoesNotContain(OverlayTexts(w), t => t == "New · 2 chats");
        Assert.Equal("4 chats would move; 3 chats would stay unfiled.", Summary(w));

        // Nothing left to move: Continue is disabled with guidance.
        Pick(w, "more:existing:p-docs", "Exclude");
        Pick(w, $"more:{billing.Key}", "Exclude");
        Assert.Equal("No chats would move. Include a group or move a chat to continue.", Summary(w));
        Assert.False(Tagged<Button>(w, "organizer-continue").IsEnabled);
        Assert.False(f.Model.OrganizerContinue());
        Assert.Equal(0, f.Store.Applies);
    }

    // ---- Back ----

    [AvaloniaFact]
    public async Task BackKeepsEditsThroughConfirmAndScopeWithoutReanalyzing()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        var billing = f.Model.OrganizerReview!.NewGroups.Single(g => g.Name == "Billing");
        Rename(w, billing.Key, "Finance");
        Pick(w, "more:existing:p-docs", "Exclude");
        Press(w, Tagged<Button>(w, "organizer-continue"), PhysicalKey.Enter);
        Assert.Equal(OrganizerStep.Confirm, f.Model.OrganizerStep);

        Press(w, Tagged<Button>(w, "organizer-back"), PhysicalKey.Enter);
        Assert.Equal(OrganizerStep.Review, f.Model.OrganizerStep);
        Assert.Equal("Finance", Tagged<TextBox>(w, $"name:{billing.Key}").Text);
        Assert.Contains("1 suggested addition · Excluded, stays unfiled", OverlayTexts(w));
        Assert.Equal("5 chats would move; 2 chats would stay unfiled.", Summary(w));

        Press(w, Tagged<Button>(w, "organizer-back"), PhysicalKey.Enter);
        Assert.Equal(OrganizerStep.Scope, f.Model.OrganizerStep);
        Press(w, Tagged<Button>(w, "organizer-resume"), PhysicalKey.Enter);
        Assert.Equal(OrganizerStep.Review, f.Model.OrganizerStep);
        Assert.Equal("Finance", Tagged<TextBox>(w, $"name:{billing.Key}").Text);
        Assert.Equal("5 chats would move; 2 chats would stay unfiled.", Summary(w));
        Assert.Single(f.Session.Requests); // Back never re-runs the analysis
        Assert.Equal(0, f.Store.Applies);
    }

    // ---- failed Apply ----

    [AvaloniaFact]
    public async Task FailedApplyKeepsTheReviewAndALostAnswerResendsTheSameAction()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        var billing = f.Model.OrganizerReview!.NewGroups.Single(g => g.Name == "Billing");
        Rename(w, billing.Key, "Finance");
        Press(w, Tagged<Button>(w, "organizer-continue"), PhysicalKey.Enter);

        f.Session.Faults.Enqueue(StatusCode.InvalidArgument);
        Click(w, Tagged<Button>(w, "organizer-apply"));
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Confirm && f.Session.Mutations.Count == 1);
        Assert.True(w.ProjectOrganizerOpen);
        Assert.Equal(WorkspaceViewModel.ProjectsRejected, StatusText(w));
        Assert.Equal(["Finance", "Infra"], f.Model.OrganizerReview!.Summarize().ProjectsToCreate);
        Assert.Equal(0, f.Store.Applies);
        Assert.Equal("Apply", AutomationProperties.GetName(Tagged<Button>(w, "organizer-apply")));

        f.Session.Faults.Enqueue(StatusCode.Unavailable);
        Click(w, Tagged<Button>(w, "organizer-apply"));
        await WaitAsync(w, () => f.Session.Mutations.Count == 2 && f.Model.OrganizerStep == OrganizerStep.Confirm);
        Assert.Equal(WorkspaceViewModel.ProjectsUnconfirmed, StatusText(w));
        Assert.True(f.Model.OrganizerApplyPending);
        var retry = Tagged<Button>(w, "organizer-apply");
        Assert.Equal("Try Apply again", AutomationProperties.GetName(retry));
        Click(w, retry);
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Closed);
        Assert.Equal(3, f.Session.Mutations.Count);
        Assert.NotEqual(f.Session.Mutations[0].ActionId, f.Session.Mutations[1].ActionId); // a rejected action is not reused
        Assert.Equal(f.Session.Mutations[1], f.Session.Mutations[2]); // the lost one is resent unchanged
        Assert.Equal(1, f.Store.Applies);
    }

    // ---- stale refresh ----

    [AvaloniaFact]
    public async Task ChangesElsewhereRefreshTheOpenReviewAndKeepEdits()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        var billing = f.Model.OrganizerReview!.NewGroups.Single(g => g.Name == "Billing");
        Rename(w, billing.Key, "Finance");
        Press(w, Tagged<Button>(w, "organizer-continue"), PhysicalKey.Enter);
        Assert.Equal(OrganizerStep.Confirm, f.Model.OrganizerStep);

        f.Store.ExternalMove("b1", "p-ops"); // filed by hand in another window
        await f.Model.RefreshProjectsAsync();
        Settle(w);
        Assert.Equal(OrganizerStep.Review, f.Model.OrganizerStep); // back to review to check it
        Assert.Equal(WorkspaceViewModel.OrganizerRefreshed, StatusText(w));
        var review = f.Model.OrganizerReview!;
        Assert.Equal(1, review.DroppedByRefresh);
        Assert.Null(review.PlaceOf("b1"));
        Assert.Equal(5, review.Revision);
        Assert.Equal("Finance", Tagged<TextBox>(w, $"name:{billing.Key}").Text);
        Assert.Equal("5 chats would move; 1 chat would stay unfiled.", Summary(w));
        Assert.Equal(0, f.Store.Applies);
    }

    [AvaloniaFact]
    public async Task StaleApplyWritesNothingRefreshesAndTheNextApplyLands()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        Press(w, Tagged<Button>(w, "organizer-continue"), PhysicalKey.Enter);

        f.Store.ExternalDelete("p-docs"); // the client has not seen this yet
        Click(w, Tagged<Button>(w, "organizer-apply"));
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Review);
        Assert.Equal(0, f.Store.Applies);
        Assert.Equal(WorkspaceViewModel.OrganizerRefreshed, StatusText(w));
        var review = f.Model.OrganizerReview!;
        Assert.Empty(review.ExistingGroups);
        Assert.Equal(["n1", "d1"], review.NeedsReview); // the deleted project's chat waits for a decision
        Assert.Equal("5 chats would move; 2 chats would stay unfiled.", Summary(w));

        Press(w, Tagged<Button>(w, "organizer-continue"), PhysicalKey.Enter);
        Click(w, Tagged<Button>(w, "organizer-apply"));
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Closed);
        Assert.Equal(2, f.Session.Mutations.Count);
        Assert.Equal(5, f.Session.Mutations[1].ExpectedRevision);
        Assert.Equal(1, f.Store.Applies);
        Assert.Null(f.Store.ProjectOf("d1"));
    }

    // ---- duplicate Apply ----

    [AvaloniaFact]
    public async Task ApplyInFlightCannotBeRepeatedOrClosed()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        Press(w, Tagged<Button>(w, "organizer-continue"), PhysicalKey.Enter);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Session.Hold = hold.Task;

        var apply = Tagged<Button>(w, "organizer-apply");
        Assert.True(apply.Focus(NavigationMethod.Tab));
        Press(w, PhysicalKey.Enter);
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Applying && f.Session.Mutations.Count == 1);
        Assert.Contains("Applying…", OverlayTexts(w));
        Assert.All(OverlayButtons(w), b => Assert.False(b.IsEnabled)); // Apply, Back and Cancel
        Press(w, PhysicalKey.Enter);
        Press(w, PhysicalKey.Escape);
        Assert.True(w.ProjectOrganizerOpen); // Escape does not abandon an Apply in flight
        Assert.Equal(ProjectOutcome.Unavailable, await f.Model.ApplyProjectOrganizerAsync());
        Assert.False(f.Model.CloseProjectOrganizer());

        hold.SetResult();
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Closed);
        Assert.Single(f.Session.Mutations);
        Assert.Equal(1, f.Store.Applies);
        Assert.False(w.ProjectOrganizerOpen);
    }

    // ---- helpers ----

    private static Button OpenFromEntry(Fixture f)
    {
        var entry = Assert.Single(f.Window.GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Organize projects");
        Assert.True(entry.Focus(NavigationMethod.Tab));
        Press(f.Window, PhysicalKey.Enter);
        Assert.True(f.Window.ProjectOrganizerOpen);
        Assert.Equal(OrganizerStep.Scope, f.Model.OrganizerStep);
        return entry;
    }

    private static async Task ReviewAsync(Fixture f)
    {
        OpenFromEntry(f);
        Click(f.Window, Tagged<Button>(f.Window, "organizer-analyze"));
        await WaitAsync(f.Window, () => f.Model.OrganizerStep == OrganizerStep.Review);
    }

    private static Control? Focused(Window w) => w.FocusManager?.GetFocusedElement() as Control;

    // Tab and Shift+Tab move focus but never out of the card.
    private static void AssertTabCycles(Window w)
    {
        var overlay = ((MainWindow)w).ProjectOrganizerOverlay!;
        for (var i = 0; i < 30; i++)
        {
            Press(w, PhysicalKey.Tab, i % 3 == 2 ? RawInputModifiers.Shift : RawInputModifiers.None);
            var focused = Focused(w);
            Assert.NotNull(focused);
            Assert.Contains(overlay, focused!.GetVisualAncestors());
        }
    }

    private static T Tagged<T>(Window w, string tag) where T : Control =>
        Assert.Single(((MainWindow)w).ProjectOrganizerOverlay!.GetVisualDescendants().OfType<T>(),
            c => c.Tag as string == tag && c.IsEffectivelyVisible);

    private static bool OverlayTagged(Window w, string tag) =>
        ((MainWindow)w).ProjectOrganizerOverlay!.GetVisualDescendants().OfType<Control>().Any(c => c.Tag as string == tag && c.IsEffectivelyVisible);

    private static Button[] OverlayButtons(Window w) =>
        ((MainWindow)w).ProjectOrganizerOverlay!.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b is not CheckBox).ToArray();

    private static string[] OverlayTexts(Window w) =>
        ((MainWindow)w).ProjectOrganizerOverlay!.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)).Select(t => t.Text!).ToArray();

    private static string? StatusText(Window w) =>
        Assert.Single(((MainWindow)w).ProjectOrganizerOverlay!.GetVisualDescendants().OfType<TextBlock>(),
            t => AutomationProperties.GetName(t) == "Organizer status") is { IsVisible: true } s ? s.Text : null;

    // The review's live preview line (last text in the review body).
    private static string Summary(Window w)
    {
        var texts = OverlayTexts(w);
        return Assert.Single(texts, t => t.Contains(" would move; ", StringComparison.Ordinal) || t.StartsWith("No chats would move", StringComparison.Ordinal) ||
            t.Contains("project", StringComparison.Ordinal) && (t.StartsWith("A project named", StringComparison.Ordinal) ||
            t.StartsWith("Name every", StringComparison.Ordinal) || t.StartsWith("Two new projects", StringComparison.Ordinal)));
    }

    private static void Toggle(Window w, string tag) => Press(w, Tagged<ToggleSwitch>(w, tag), PhysicalKey.Space);

    private static void Rename(Window w, string key, string name)
    {
        if (!OverlayTagged(w, $"name:{key}")) Pick(w, $"more:{key}", "Rename…");
        var box = Tagged<TextBox>(w, $"name:{key}");
        Assert.True(box.Focus(NavigationMethod.Tab));
        box.SelectAll();
        if (name.Length == 0) Press(w, PhysicalKey.Delete);
        else w.KeyTextInput(name);
        Settle(w);
    }

    private static ContextMenu OpenButtonMenu(Window w, string tag)
    {
        var button = Tagged<Button>(w, tag);
        Press(w, button, PhysicalKey.Enter);
        var menu = Assert.IsType<ContextMenu>(button.ContextMenu);
        Assert.True(menu.IsOpen);
        return menu;
    }

    private static void Pick(Window w, string tag, string item)
    {
        Activate(Items(OpenButtonMenu(w, tag)).Single(i => AutomationProperties.GetName(i) == item));
        Settle(w);
    }

    private static MenuItem[] Items(ItemsControl menu) => menu.Items.OfType<MenuItem>().ToArray();

    private static void Activate(MenuItem item)
    {
        Settle(item);
        Assert.True(item.Focus(NavigationMethod.Tab));
        var top = Assert.IsAssignableFrom<TopLevel>(TopLevel.GetTopLevel(item));
        top.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        top.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Settle(Visual visual)
    {
        Dispatcher.UIThread.RunJobs();
        TopLevel.GetTopLevel(visual)?.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Press(Window w, Control target, PhysicalKey key)
    {
        Assert.True(target.Focus(NavigationMethod.Tab));
        Press(w, key);
    }

    private static void Press(TopLevel top, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        top.KeyPressQwerty(key, modifiers);
        top.KeyReleaseQwerty(key, modifiers);
        Settle(top);
    }

    private static void Click(Window w, Control c)
    {
        var p = c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), w)!.Value;
        w.MouseMove(p);
        w.MouseDown(p, MouseButton.Left);
        w.MouseUp(p, MouseButton.Left);
        Settle(w);
    }

    private static async Task WaitAsync(Window w, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        do
        {
            Settle(w);
            if (condition()) return;
            await Task.Delay(10);
        } while (DateTime.UtcNow < deadline);
        Assert.Fail("The organizer did not settle.");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly HomeScope home = new();
        private readonly CancellationTokenSource lifetime = new();
        public Store Store { get; } = new();
        public Session Session { get; private set; } = null!;
        public WorkspaceViewModel Model { get; } = new() { LateTitleDelays = [] };
        public MainWindow Window { get; private set; } = null!;

        public string InvitationPath => Path.Combine(home.Folder.FullName, "nav", OrganizerInvitationStore.FileName);

        public static async Task<Fixture> StartAsync(bool welcome = false, Action<MainWindow>? prepare = null, double width = 1440, double height = 860, IReadOnlyList<ChatSummary>? chats = null)
        {
            var f = new Fixture();
            try
            {
                f.Session = new Session(f.Store, chats);
                var nav = new ChatNavigation(Path.Combine(f.home.Folder.FullName, "nav", "chat-navigation.json"));
                await f.Model.ConfigureNavigationAsync("organizer-editing", nav);
                await f.Model.LoadAsync(f.Session, "organizer-editing", f.lifetime.Token);
                await f.Model.HistoryLoaded;
                await f.Model.RefreshProjectsAsync();
                if (!welcome) f.Model.AnswerOrganizerInvitation(); // most tests open the organizer themselves
                f.Window = new MainWindow { DataContext = f.Model, Width = width, Height = height };
                prepare?.Invoke(f.Window);
                f.Window.Show();
                Settle(f.Window);
                return f;
            }
            catch
            {
                await f.DisposeAsync();
                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            lifetime.Cancel();
            foreach (var owned in Window?.OwnedWindows.ToArray() ?? []) owned.Close();
            Window?.Close();
            lifetime.Dispose();
            home.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    // HOME and USERPROFILE point at a throwaway folder for the test.
    private sealed class HomeScope : IDisposable
    {
        private readonly string? home = Environment.GetEnvironmentVariable("HOME");
        private readonly string? profile = Environment.GetEnvironmentVariable("USERPROFILE");
        public DirectoryInfo Folder { get; } = Directory.CreateTempSubdirectory("cercano-organizer-editing-home-");

        public HomeScope()
        {
            Environment.SetEnvironmentVariable("HOME", Folder.FullName);
            Environment.SetEnvironmentVariable("USERPROFILE", Folder.FullName);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("HOME", home);
            Environment.SetEnvironmentVariable("USERPROFILE", profile);
            try { Folder.Delete(recursive: true); } catch (IOException) { }
        }
    }

    // In-memory project store: ABORTED on a stale revision, one batch = one Undo step.
    private sealed class Store
    {
        private readonly Dictionary<string, string> projects = new(StringComparer.Ordinal) { ["p-docs"] = "Docs", ["p-ops"] = "Ops" };
        private readonly Dictionary<string, string> membership = new(StringComparer.Ordinal) { ["f1"] = "p-docs" };
        private readonly List<(string Action, string Label)> history = [];
        private int next;
        public long Revision { get; private set; } = 4;
        public int Applies { get; private set; }

        public string? ProjectOf(string chat) => membership.GetValueOrDefault(chat);

        public void ExternalCreate(int count)
        {
            for (var i = 1; i <= count; i++) projects[$"p-many-{i:00}"] = $"Project {i:00}";
            Revision++;
        }

        public void ExternalMove(string chat, string project)
        {
            membership[chat] = project;
            Revision++;
        }

        public void ExternalDelete(string project)
        {
            projects.Remove(project);
            foreach (var m in membership.Where(m => m.Value == project).Select(m => m.Key).ToArray()) membership.Remove(m);
            Revision++;
        }

        public Wire.ProjectSnapshot Snapshot()
        {
            var s = new Wire.ProjectSnapshot { Revision = Revision };
            foreach (var (id, name) in projects.OrderBy(p => p.Key, StringComparer.Ordinal))
                s.Projects.Add(new Wire.ProjectSummary { Id = id, Name = name, MemberCount = membership.Values.Count(v => v == id) });
            foreach (var (c, p) in membership.OrderBy(m => m.Key, StringComparer.Ordinal))
                s.Memberships.Add(new Wire.ProjectMembership { ConversationId = c, ProjectId = p });
            if (history.LastOrDefault() is { Action: not null } top)
                s.NextUndo = new Wire.ProjectUndoStep { ActionId = top.Action, Kind = "action", Label = top.Label, Seq = history.Count };
            return s;
        }

        public Wire.ProjectMutationResponse Mutate(Wire.ProjectMutationRequest r)
        {
            if (r.ExpectedRevision != Revision) throw new RpcException(new(StatusCode.Aborted, "stale"));
            if (r.ChangeCase != Wire.ProjectMutationRequest.ChangeOneofCase.Batch) throw new RpcException(new(StatusCode.InvalidArgument, "unsupported"));
            var keys = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in r.Batch.NewProjects)
            {
                keys[p.Key] = "p" + ++next;
                projects[keys[p.Key]] = p.Name;
            }
            foreach (var m in r.Batch.Moves) membership[m.ConversationId] = m.ProjectId.Length != 0 ? m.ProjectId : keys[m.NewProjectKey];
            var created = r.Batch.NewProjects.Count;
            var label = $"Undo Organize {r.Batch.Moves.Count} chats" + (created == 0 ? "" : $" ({created} new project{(created == 1 ? "" : "s")})");
            Revision++;
            Applies++;
            history.Add((r.ActionId, label));
            return new Wire.ProjectMutationResponse
            {
                Result = new() { ActionId = r.ActionId, Kind = "action", Label = label, Revision = Revision },
                Snapshot = Snapshot(),
            };
        }
    }

    // Synthetic agent: fake chats, the store above, a scripted analysis, injectable Apply faults and a hold gate.
    private sealed class Session(Store store, IReadOnlyList<ChatSummary>? chats = null) : IAgentSession, IProjectSession, IProjectOrganizerSession
    {
        public List<OrganizerAnalysisRequest> Requests { get; } = [];
        public List<Wire.ProjectMutationRequest> Mutations { get; } = [];
        public Queue<StatusCode> Faults { get; } = new();
        public Task? Hold { get; set; }
        public OrganizerSuggestions? Answer { get; set; } // replaces the scripted analysis

        public async Task<OrganizerSuggestions> AnalyzeProjectsAsync(OrganizerAnalysisRequest request, CancellationToken token)
        {
            await Task.Yield();
            Requests.Add(request);
            if (Answer is { } answer) return answer with { Revision = store.Revision };
            var s = request.Scope;
            var billing = s.IncludeArchived ? new[] { "b1", "b2", "b3", "arch" } : ["b1", "b2", "b3"];
            var review = new List<string> { "n1" };
            if (!s.SuggestNew) review.AddRange([.. billing, "i1", "i2"]);
            if (!s.MatchExisting) review.Add("d1");
            return new OrganizerSuggestions(
                store.Revision,
                s.MatchExisting ? [new("p-docs", ["d1"])] : [],
                s.SuggestNew ? [new("Billing", billing), new("Infra", ["i1", "i2"])] : [],
                review);
        }

        public async Task<Wire.ProjectMutationResponse> MutateProjectsAsync(Wire.ProjectMutationRequest request, CancellationToken token)
        {
            Mutations.Add(request.Clone());
            if (Hold is { } hold) await hold;
            await Task.Yield();
            if (Faults.TryDequeue(out var fault)) throw new RpcException(new(fault, "synthetic"));
            return store.Mutate(request);
        }

        public async Task<Wire.ProjectSnapshot> GetProjectSnapshotAsync(CancellationToken token)
        {
            await Task.Yield();
            return store.Snapshot();
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult(chats ?? Chats);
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
