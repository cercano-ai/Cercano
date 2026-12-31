using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Phase 5 item 1 in the real window: the one-time invitation (count, Not now, accept) and the
// lasting entry points from the Projects area and the Unfiled header. Every path ends in
// MainWindow.OpenProjectOrganizer(); none starts analysis or changes the store. Reuses the
// ProjectOrganizerWindowTests fixture: synthetic chats, in-memory store, isolated HOME.
public sealed partial class ProjectOrganizerWindowTests
{
    private static Border Invitation(Window window) =>
        Assert.Single(window.GetVisualDescendants().OfType<Border>(), b => b.Name == "OrganizerInvitation");

    private static Button Named(Window window, string name) => Assert.Single(Buttons(window), b => Name(b) == name);

    [AvaloniaFact]
    public async Task InvitationShowsCountAndNotNowHidesItForGood()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model) = (f.Window, f.Model);
        var requests = 0;
        window.ProjectOrganizerRequested += () => requests++;
        Assert.True(Invitation(window).IsEffectivelyVisible);
        var text = Assert.Single(Invitation(window).GetVisualDescendants().OfType<TextBlock>(), t => t.Name == "OrganizerInvitationText");
        Assert.Contains("1 earlier chat is not in a project", text.Text);
        Assert.Equal(0, f.Store.Applies);

        var notNow = Named(window, "Not now");
        Assert.True(notNow.Focus(NavigationMethod.Tab));
        Press(window, PhysicalKey.Space);
        Assert.False(model.ShowOrganizerInvitation);
        Assert.False(Invitation(window).IsEffectivelyVisible);
        Assert.Equal(0, requests); // Not now opens nothing
        Assert.Equal(0, f.Store.Applies);
        var entry = Named(window, "Organize projects");
        Assert.True(entry.IsFocused); // focus moves to the lasting entry point
        Assert.True(entry.IsEnabled);
    }

    [AvaloniaFact]
    public async Task AcceptingOpensTheOrganizerOnceAndAnswersTheInvitation()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model) = (f.Window, f.Model);
        var requests = 0;
        window.ProjectOrganizerRequested += () => requests++;
        Click(window, Named(window, "Organize projects now"));
        Assert.Equal(1, requests);
        Assert.False(model.ShowOrganizerInvitation);
        Assert.Equal(0, f.Store.Applies); // opening never applies changes
    }

    [AvaloniaFact]
    public async Task ProjectsAndUnfiledEntryPointsOpenTheOrganizer()
    {
        await using var f = await Fixture.StartAsync();
        var window = f.Window;
        var requests = 0;
        window.ProjectOrganizerRequested += () => requests++;

        var entry = Named(window, "Organize projects");
        Assert.True(entry.Focus(NavigationMethod.Tab));
        Press(window, PhysicalKey.Enter);
        Assert.Equal(1, requests);

        var menu = OpenMenu(window, Header(window, "Expand Unfiled"));
        var item = Assert.Single(Items(menu));
        Assert.Equal("Organize projects", AutomationProperties.GetName(item));
        Activate(item);
        Assert.Equal(2, requests);
        Assert.True(f.Model.ShowOrganizerInvitation); // entry points do not answer the invitation
        Assert.Equal(0, f.Store.Applies);
    }

    [AvaloniaFact]
    public async Task OlderAgentHasNoInvitationOrEntryPoints()
    {
        await using var f = await Fixture.StartAsync(older: true);
        var window = f.Window;
        Assert.False(Invitation(window).IsEffectivelyVisible);
        Assert.DoesNotContain(Buttons(window), b => Name(b) is "Organize projects" or "Organize projects now");
    }
}
