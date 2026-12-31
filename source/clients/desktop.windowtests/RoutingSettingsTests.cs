using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Google.Protobuf;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class RoutingSettingsTests
{
    [AvaloniaFact]
    public async Task WholeDraftPreservesUnknownDataAndReloadsAfterSave()
    {
        using var fixture = new Fixture();
        var original = fixture.Snapshot.Assignments.Clone();
        await fixture.OpenAsync();
        Assert.False(fixture.Save.IsEnabled);
        Assert.Equal("beta", fixture.Field("Primary backup 1").SelectedItem);
        fixture.Field("Primary backup 2").SelectedItem = "delta";
        fixture.Field("Primary backup 1").SelectedItem = "None";
        fixture.Field("Primary backup 2").SelectedItem = "beta";
        fixture.Field("Secondary").SelectedItem = "delta";
        fixture.Field("Secondary backup 1").SelectedItem = "gamma";
        fixture.Field("Chat tier").SelectedItem = "2: Secondary";
        fixture.Field("Chat quality").SelectedItem = "Light";
        fixture.Field("Review tier").SelectedItem = "3: Local";
        Assert.True(fixture.Save.IsEnabled);
        Assert.Equal(original, fixture.Snapshot.Assignments);
        fixture.Click(fixture.Save);

        Assert.Equal(original, fixture.Expected);
        var desired = original.Clone();
        desired.PrimaryBackups.AddRange(new[] { "delta", "beta" });
        desired.PrimaryBackup = desired.Secondary = "delta";
        desired.SecondaryBackups.AddRange(new[] { "gamma" });
        desired.SecondaryBackup = "gamma";
        desired.Tasks["chat"].Destination = "secondary";
        desired.Tasks["chat"].Quality = "economy";
        desired.Tasks["review"] = new() { Destination = "local" };
        Assert.Equal(desired, fixture.Written);
        Assert.Equal(2, fixture.Reads);
        Assert.Contains("Restart required.", fixture.Text);
        Assert.False(fixture.Save.IsEnabled);
    }

    [AvaloniaFact]
    public async Task OrderedSecondaryBackupsRoundtripAndGuardDuplicates()
    {
        using var fixture = new Fixture();
        fixture.Snapshot.Assignments.SecondaryBackups.AddRange(new[] { "beta", "delta" });
        fixture.Snapshot.Assignments.SecondaryBackup = "beta"; // scalar mirrors the first entry
        var original = fixture.Snapshot.Assignments.Clone();
        await fixture.OpenAsync();
        Assert.Equal("beta", fixture.Field("Secondary backup 1").SelectedItem);
        Assert.Equal("delta", fixture.Field("Secondary backup 2").SelectedItem);
        Assert.Equal("None", fixture.Field("Secondary backup 3").SelectedItem); // trailing add row
        Assert.False(fixture.Save.IsEnabled);
        fixture.Field("Secondary backup 2").SelectedItem = "beta"; // duplicate of backup 1
        Assert.Contains("Choose different accounts", fixture.Text);
        Assert.False(fixture.Save.IsEnabled);
        fixture.Click(fixture.Save);
        Assert.Null(fixture.Written);
        fixture.Field("Secondary backup 2").SelectedItem = "delta";
        fixture.Field("Secondary backup 1").SelectedItem = "None";
        fixture.Field("Secondary backup 2").SelectedItem = "gamma";
        Assert.False(fixture.Save.IsEnabled); // secondary cannot back itself up
        fixture.Field("Secondary backup 2").SelectedItem = "beta";
        Assert.True(fixture.Save.IsEnabled);
        fixture.Click(fixture.Save);
        var desired = original.Clone();
        desired.SecondaryBackups.Clear();
        desired.SecondaryBackups.AddRange(new[] { "delta", "beta" });
        desired.SecondaryBackup = "delta";
        Assert.Equal(desired, fixture.Written);
        Assert.Equal(desired, fixture.Snapshot.Assignments); // roundtrip: the stored routes match the draft
    }

    [AvaloniaFact]
    public async Task RedirectLoopAndDuplicateBackupsBlockSaveThenConflictReloadsAgentState()
    {
        using var fixture = new Fixture { Conflict = true };
        await fixture.OpenAsync();
        fixture.Field("Secondary redirect").SelectedItem = "Local";
        fixture.Field("Local redirect").SelectedItem = "Secondary";
        Assert.Contains("loop", fixture.Text);
        Assert.False(fixture.Save.IsEnabled);
        fixture.Click(fixture.Save);
        fixture.Field("Local redirect").SelectedItem = "Primary";
        fixture.Field("Primary backup 2").SelectedItem = "beta";
        Assert.False(fixture.Save.IsEnabled);
        fixture.Click(fixture.Save);
        Assert.Null(fixture.Written);
        fixture.Field("Primary backup 2").SelectedItem = "gamma";
        Assert.True(fixture.Save.IsEnabled);
        fixture.Click(fixture.Save);
        Assert.Equal("local", fixture.Written!.SecondaryRedirect);
        Assert.Equal("primary", fixture.Written.LocalRedirect);
        Assert.Contains("Routing changed", fixture.Text);
        Assert.Equal("No redirect", fixture.Field("Local redirect").SelectedItem);
        Assert.False(fixture.Save.IsEnabled);
    }

    [AvaloniaFact]
    public async Task PinnedOwnerSavesAssignmentsIncludingTheLocalRuntime()
    {
        using var fixture = new Fixture { IsPinned = true };
        await fixture.OpenAsync();
        Assert.True(fixture.Field("Primary").IsEffectivelyEnabled);
        fixture.Field("Primary").SelectedItem = "delta";
        fixture.Field("Secondary").SelectedItem = "Local (open runtime)";
        fixture.Click(fixture.Save);
        Assert.Equal("delta", fixture.Written!.Primary);
        Assert.Equal("local", fixture.Written.Secondary);
        Assert.Equal("Local (open runtime)", fixture.Field("Secondary").SelectedItem);
    }

    [AvaloniaFact]
    public async Task CachedPageCancelsPendingReadAndRejectsStaleWrites()
    {
        using var fixture = new Fixture();
        using var visit = new CancellationTokenSource();
        var delayed = new TaskCompletionSource<Agent.RoutingSnapshot>();
        fixture.Pending = delayed.Task;
        var first = fixture.OpenAsync(visit.Token);
        var request = fixture.Request;
        visit.Cancel();
        Assert.True(request.IsCancellationRequested);
        fixture.Pending = null;
        await fixture.Page.RefreshAsync(default);
        delayed.SetResult(new() { Assignments = new() { Primary = "stale" } });
        await first;
        Assert.Equal("alpha", fixture.Field("Primary").SelectedItem);
        fixture.Field("Primary").SelectedItem = "delta";
        Assert.True(fixture.Save.IsEnabled);
        var previous = fixture.Request;
        await fixture.Workspace.LoadAsync(fixture, "reconnected", default);
        Assert.True(previous.IsCancellationRequested);
        fixture.Click(fixture.Save);
        Assert.Null(fixture.Written);
    }

    [AvaloniaFact]
    public async Task RenamedAccountsShowTheirNameAndSaveTheirProfileKey()
    {
        using var fixture = new Fixture();
        fixture.Snapshot.Profiles.Single(p => p.Name == "delta").ProfileLabel = "Client A";
        await fixture.OpenAsync();
        fixture.Field("Primary").SelectedItem = "Client A";
        fixture.Click(fixture.Save);
        Assert.Equal("delta", fixture.Written!.Primary);
        Assert.Equal("Client A", fixture.Field("Primary").SelectedItem);
    }

    [AvaloniaFact]
    public async Task ResetKeepsUnknownTasksAndNestedWireFields()
    {
        using var fixture = new Fixture();
        var desired = fixture.Snapshot.Assignments.Clone();
        await fixture.OpenAsync();
        fixture.Click(fixture.Button("Reset task defaults"));
        fixture.Click(fixture.Save);
        desired.Tasks["chat"].Quality = "";
        Assert.Equal(desired, fixture.Written);
    }

    [AvaloniaFact]
    public async Task ProjectOrganizerRouteIsIndependentOfCompactionAndChat()
    {
        using var fixture = new Fixture();
        fixture.Snapshot.Assignments.Tasks["compaction"] = new() { Destination = "local", Quality = "premium" };
        fixture.Snapshot.Assignments.SecondaryRedirect = "local";
        var original = fixture.Snapshot.Assignments.Clone();
        await fixture.OpenAsync();
        // Inherits the agent default (Secondary / Light), never Compaction's saved choice.
        Assert.Equal("Default", fixture.Field("Project organizer tier").SelectedItem);
        Assert.Equal("Default", fixture.Field("Project organizer quality").SelectedItem);
        Assert.False(fixture.Save.IsEnabled);
        fixture.Field("Compaction & recap tier").SelectedItem = "1: Primary";
        fixture.Field("Chat tier").SelectedItem = "3: Local";
        Assert.Equal("Default", fixture.Field("Project organizer tier").SelectedItem);
        fixture.Field("Project organizer quality").SelectedItem = "Standard";
        fixture.Click(fixture.Save);
        var desired = original.Clone();
        desired.Tasks["compaction"].Destination = "primary";
        desired.Tasks["chat"].Destination = "local";
        desired.Tasks["project_organizer"] = new() { Quality = "standard" };
        Assert.Equal(desired, fixture.Written);

        // Reset clears the organizer override; it does not relink to Compaction.
        fixture.Click(fixture.Button("Reset task defaults"));
        fixture.Click(fixture.Save);
        Assert.False(fixture.Written!.Tasks.ContainsKey("project_organizer"));
        Assert.Equal("Default", fixture.Field("Project organizer tier").SelectedItem);
        Assert.Equal("Default", fixture.Field("Project organizer quality").SelectedItem);
    }

    [Fact]
    public void SetupWizardIncludesProjectOrganizerRoute() =>
        Assert.Contains("project_organizer", SetupWizardFlow.TaskNames);

    private sealed class Fixture : IAgentSession, IRoutingSession
    {
        public WorkspaceViewModel Workspace { get; } = new();
        public RoutingSettings Page { get; }
        private readonly Window window;
        public bool IsPinned { get; init; }
        public bool Conflict { get; init; }
        public int Reads;
        public CancellationToken Request;
        public Task<Agent.RoutingSnapshot>? Pending;
        public Agent.RoutingAssignments? Expected, Written;
        public Agent.RoutingSnapshot Snapshot { get; } = new()
        {
            Assignments = new() { Primary = "alpha", PrimaryBackup = "beta", Secondary = "gamma" },
            Profiles = { new Agent.CloudProfileInfo() { Name = "alpha" }, new Agent.CloudProfileInfo() { Name = "beta" }, new Agent.CloudProfileInfo() { Name = "gamma" }, new Agent.CloudProfileInfo() { Name = "delta" } }
        };

        public Fixture()
        {
            byte[] unknown = [0xa0, 0x06, 1]; // field 100
            Snapshot.Assignments.MergeFrom(unknown);
            Snapshot.Assignments.Tasks["chat"] = Agent.TaskModelAssignment.Parser.ParseFrom(unknown);
            Snapshot.Assignments.Tasks["chat"].Quality = "standard";
            Snapshot.Assignments.Tasks["future"] = new() { Destination = "new", Quality = "advanced" };
            Page = new RoutingSettings(Workspace);
            window = new Window { Content = new ScrollViewer { Content = Page }, Width = 900, Height = 800 };
            window.Show();
        }

        public async Task OpenAsync(CancellationToken token = default)
        {
            await Workspace.LoadAsync(this, "fixture", default);
            await Page.RefreshAsync(token);
            window.UpdateLayout();
        }

        public ComboBox Field(string name) => Page.GetVisualDescendants().OfType<ComboBox>().Single(c => AutomationProperties.GetName(c) == name);
        public Button Button(string label) => Page.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, label));
        public Button Save => Button("Save routing");
        public string Text => string.Join(" ", Page.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
        public void Click(Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            window.UpdateLayout();
        }

        public Task<Agent.RoutingSnapshot> ReadRoutesAsync(CancellationToken token)
        {
            Reads++;
            Request = token;
            return Pending ?? Task.FromResult(Snapshot);
        }

        public Task<string> SaveRoutesAsync(Agent.RoutingAssignments expected, Agent.RoutingAssignments draft, CancellationToken token)
        {
            Expected = expected;
            Written = draft;
            if (Conflict) return Task.FromResult("Routing changed on the agent.");
            Snapshot.Assignments = draft;
            return Task.FromResult("Routing saved. Restart required.");
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() => window.Close();
    }
}
