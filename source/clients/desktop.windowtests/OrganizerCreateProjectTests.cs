using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Needs review > chat actions > Create new project…: a draft in the review until Apply.
public sealed partial class OrganizerEditingTests
{
    private const string CreateItem = "Create new project…";

    [AvaloniaFact]
    public async Task CreateNewProjectIsOfferedOnlyForNeedsReviewChatsWhenNewProjectsAreAllowed()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        Assert.Equal(CreateItem, Labels(w, "move:n1")[0]);
        Press(w, Tagged<Button>(w, "expand:existing:p-docs"), PhysicalKey.Enter);
        Assert.DoesNotContain(CreateItem, Labels(w, "move:d1"));
        Pick(w, "move:n1", "Leave unfiled");
        Assert.DoesNotContain(CreateItem, Labels(w, "move:n1"));

        // The agent refuses new projects from a run that did not allow them, so the item is not offered.
        Press(w, PhysicalKey.Escape);
        OpenFromEntry(f);
        Press(w, Tagged<Button>(w, "scope-advanced"), PhysicalKey.Enter);
        Toggle(w, "scope-new");
        Click(w, Tagged<Button>(w, "organizer-analyze"));
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Review);
        Assert.DoesNotContain(CreateItem, Labels(w, "move:n1"));
    }

    [AvaloniaTheory, InlineData(true), InlineData(false)]
    public async Task CancellingCreateNewProjectChangesNothing(bool escape)
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        var review = f.Model.OrganizerReview!;
        var before = State(review);
        var dialog = await OpenCreateAsync(f, "n1");
        InDialog<TextBox>(dialog, "create-name").Text = "Research";
        if (!escape) Assert.True(InDialog<Button>(dialog, "create-cancel").Focus(NavigationMethod.Tab));
        CloseWith(dialog, escape ? PhysicalKey.Escape : PhysicalKey.Enter);
        await WaitAsync(w, () => w.OwnedWindows.Count == 0 && Focused(w)?.Tag as string == "move:n1");
        Assert.Same(review, f.Model.OrganizerReview);
        Assert.Equal(before, State(review));
        Assert.True(w.ProjectOrganizerOpen);
        Assert.Empty(f.Session.Mutations);
    }

    [AvaloniaFact]
    public async Task CreateNewProjectRejectsInvalidAndDuplicateNames()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        var review = f.Model.OrganizerReview!;
        Pick(w, $"more:{review.NewGroups.Single(g => g.Name == "Infra").Key}", "Exclude"); // still a duplicate
        var before = State(review);
        var dialog = await OpenCreateAsync(f, "n1");
        var box = InDialog<TextBox>(dialog, "create-name");
        var create = InDialog<Button>(dialog, "create-confirm");
        Assert.False(create.IsEnabled); // empty
        foreach (var (name, problem) in new[]
                 {
                     ("   ", "Enter a project name."),
                     (" docs ", "A project named “docs” already exists."),
                     ("ops", "A project named “ops” already exists."), // not in the review
                     ("BILLING", "A new project named “BILLING” is already in this review."),
                     ("infra", "A new project named “infra” is already in this review."),
                     ("a\u0001b", "Project names cannot contain control or invalid characters."),
                     (new string('x', 121), "Project names can have at most 120 characters."),
                 })
        {
            box.Text = name;
            Settle(dialog);
            Assert.False(create.IsEnabled);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text?.StartsWith(problem) == true);
            Press(dialog, box, PhysicalKey.Enter);
            Assert.True(dialog.IsVisible);
            Assert.Equal(before, State(review));
        }
        box.Text = string.Concat(Enumerable.Repeat("\U0001F4C1", 120)); // 120 characters, as the agent counts them
        Settle(dialog);
        Assert.True(create.IsEnabled);
    }

    [AvaloniaFact]
    public async Task CreatedDraftHoldsOnlyThatChatStaysEditableAndIsWrittenOnlyByApply()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        f.Session.Answer = new(0, [new("p-docs", ["d1"])], [new("Billing", ["b1"])], ["n1", "i1"]);
        await ReviewAsync(f);
        var review = f.Model.OrganizerReview!;
        var dialog = await OpenCreateAsync(f, "n1");
        InDialog<TextBox>(dialog, "create-name").Text = "  My   research ";
        CloseWith(dialog, PhysicalKey.Enter);
        await WaitAsync(w, () => w.OwnedWindows.Count == 0 && Focused(w)?.Tag as string == "move:i1"); // on to the next chat

        var draft = review.NewGroups.Single(g => g.Name == "My research");
        Assert.Equal(["n1"], draft.Chats);
        Assert.Equal(["i1"], review.NeedsReview);
        Assert.Equal(["b1"], review.NewGroups.Single(g => g.Name == "Billing").Chats);
        Assert.Equal("3 chats would move; 1 chat would stay unfiled.", Summary(w));
        Assert.Empty(f.Session.Mutations);

        Rename(w, draft.Key, "Research");
        Press(w, Tagged<Button>(w, "organizer-continue"), PhysicalKey.Enter);
        Assert.Contains("• Research (new): 1 chat", OverlayTexts(w));
        Assert.Empty(f.Session.Mutations);
        Press(w, Tagged<Button>(w, "organizer-apply"), PhysicalKey.Enter);
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Closed);
        var batch = Assert.Single(f.Session.Mutations).Batch;
        var key = batch.NewProjects.Single(p => p.Name == "Research").Key;
        Assert.Equal("n1", Assert.Single(batch.Moves, m => m.NewProjectKey == key).ConversationId);
        Assert.Equal(1, f.Store.Applies);
    }

    private static async Task<Window> OpenCreateAsync(Fixture f, string chat)
    {
        Pick(f.Window, $"move:{chat}", CreateItem);
        await WaitAsync(f.Window, () => f.Window.OwnedWindows.Count == 1);
        var dialog = f.Window.OwnedWindows[0];
        await WaitAsync(dialog, () => InDialog<TextBox>(dialog, "create-name").IsFocused);
        Assert.Equal("Create new project", dialog.Title);
        Assert.Equal("Project name", AutomationProperties.GetName(InDialog<TextBox>(dialog, "create-name")));
        return dialog;
    }

    // The press closes the dialog, so there is no window left to take the release.
    private static void CloseWith(Window dialog, PhysicalKey key) => dialog.KeyPressQwerty(key, RawInputModifiers.None);

    private static T InDialog<T>(Window dialog, string tag) where T : Control =>
        Assert.Single(dialog.GetVisualDescendants().OfType<T>(), c => c.Tag as string == tag);

    private static string[] Labels(Window w, string tag)
    {
        var menu = OpenButtonMenu(w, tag);
        var labels = Items(menu).Select(i => AutomationProperties.GetName(i)!).ToArray();
        menu.Close();
        Settle(w);
        return labels;
    }

    private static string State(OrganizerReview r) => string.Join("; ", r.Groups.Select(g => $"{g.Key} {g.Name} {g.Included} {string.Join(',', g.Chats)}")) +
        $" | {string.Join(',', r.NeedsReview)} | {string.Join(',', r.LeftUnfiled)}";
}
