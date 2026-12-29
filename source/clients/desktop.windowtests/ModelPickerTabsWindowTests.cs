using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Tiers follow the settings; All models pins one exact model of one configured account.
public class ModelPickerTabsWindowTests
{
    [AvaloniaFact]
    public async Task TiersNameTheirProviderAndFollowTheSettings()
    {
        using var agent = new Accounts();
        var (vm, window) = await OpenAsync(agent);
        try
        {
            await OpenPopoverAsync(window);
            Assert.Equal(["Automatic", "Premium", "Standard"], Rows(window).Select(Label)); // Economy is not configured.
            Assert.Equal(["Default • OpenAI / gpt-mid", "OpenAI / gpt-big", "OpenAI / gpt-mid"], Rows(window).Select(r => Text(r)[1]));
            Assert.Contains("Uses the tier settings from your next turn.", Text(Card(window)));
            Assert.False(Search(window).IsEffectivelyVisible);
            Assert.Empty(agent.Lists); // No account is contacted for the tiers.

            Click(window, Rows(window)[2]);
            await Until(() => !Popover(window).IsOpen && vm.CanPickSessionModel);
            Assert.Equal("standard", Assert.Single(agent.Writes).Tier);
            Assert.Equal("Main chat model: standard tier, now work / gpt-mid", ToolTip.GetTip(window.FindControl<Button>("ChatModelButton")!));
            await OpenPopoverAsync(window);
            Assert.Equal(["Standard"], Checked(window)); // The tier, not a guess from its model.
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task AllModelsGroupsByAccountSearchesAndPinsTheExactModel()
    {
        using var agent = new Accounts();
        var (vm, window) = await OpenAsync(agent);
        try
        {
            await OpenPopoverAsync(window);
            Click(window, Tab(window, "ModelAllTab"));
            await Until(() => Rows(window).Count == 5);
            Assert.True(Search(window).IsKeyboardFocusWithin);
            Assert.Equal(["claude", "home", "work"], agent.Lists.Order());
            var text = Text(Card(window));
            Assert.Equal(["Anthropic (claude)", "Anthropic (home)", "OpenAI"], text.Where(t => t is "OpenAI" || t.StartsWith("Anthropic")));
            Assert.Contains("Pins this model from the next turn.", text);
            Assert.DoesNotContain("No Tools", text); // Reported as unable to use tools.
            Assert.Empty(Checked(window));

            Search(window).Text = "anthropic home";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(["Claude Opus"], Rows(window).Select(Label));
            Search(window).Text = "GPT-MINI";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(["GPT mini"], Rows(window).Select(Label));
            Search(window).Text = "nothing";
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(Rows(window));
            Assert.Contains("No matching models.", Text(Card(window)));

            // Two accounts offer the same model; the pin names the chosen account.
            Search(window).Text = "home";
            Dispatcher.UIThread.RunJobs();
            Press(window, Key.Down, PhysicalKey.ArrowDown);
            Assert.True(Rows(window)[0].IsFocused);
            Press(window, Key.Up, PhysicalKey.ArrowUp);
            Assert.True(Search(window).IsKeyboardFocusWithin);
            Press(window, Key.Down, PhysicalKey.ArrowDown);
            Assert.Empty(agent.Writes);
            Press(window, Key.Enter, PhysicalKey.Enter);
            await Until(() => !Popover(window).IsOpen && vm.CanPickSessionModel);
            Assert.Equal(new SessionModelRoute("home", "claude-opus"), Assert.Single(agent.Writes).Pin);

            await OpenPopoverAsync(window); // Opens on the pin.
            await Until(() => Checked(window).Count == 1);
            Assert.EndsWith("Anthropic (home), selected", AutomationProperties.GetName(Rows(window).Single(r => r.Classes.Contains("selected"))));
            Click(window, Tab(window, "ModelTiersTab"));
            Assert.Empty(Checked(window)); // The pin is independent of every tier.
            Click(window, Rows(window)[0]);
            await Until(() => agent.Writes.Count == 2 && !Popover(window).IsOpen);
            Assert.Equal((null, null), (agent.Writes[1].Tier, agent.Writes[1].Pin));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task OneUnreadableAccountKeepsTheOthersAndTheSavedPin()
    {
        using var agent = new Accounts { Override = new("work", "gpt-retired"), Failing = "work" };
        var (vm, window) = await OpenAsync(agent);
        try
        {
            await OpenPopoverAsync(window);
            await Until(() => Rows(window).Count == 4); // The saved pin and the readable accounts.
            Assert.Equal(["gpt-retired"], Checked(window));
            Assert.Contains("Could not read this account’s models.", Text(Card(window)));
            agent.Failing = null;
            Click(window, Card(window).GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Content as string == "Check again"));
            await Until(() => Rows(window).Count == 6);
            Assert.True(Popover(window).IsOpen);
            Assert.Equal(["gpt-retired"], Checked(window));
            Press(window, Key.Escape, PhysicalKey.Escape);
            await Until(() => !Popover(window).IsOpen && vm.CanPickSessionModel);
            Assert.Empty(agent.Writes);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ATierRemovedFromTheSettingsStaysVisible()
    {
        using var agent = new Accounts { Override = new("", "", "economy") };
        var (_, window) = await OpenAsync(agent);
        try
        {
            await OpenPopoverAsync(window);
            Assert.Equal(["Economy"], Checked(window));
            Assert.Contains("Not configured in the tier settings", Text(Card(window)));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ArrowsSwitchTabsAndClosingStopsUnfinishedLists()
    {
        using var agent = new Accounts { Hold = true };
        var (vm, window) = await OpenAsync(agent, 800, 650);
        try
        {
            await OpenPopoverAsync(window);
            Tab(window, "ModelTiersTab").Focus(NavigationMethod.Tab);
            Press(window, Key.Right, PhysicalKey.ArrowRight);
            Assert.True(Tab(window, "ModelAllTab").IsFocused);
            Assert.True(Search(window).IsEffectivelyVisible);
            Assert.Contains("Loading models…", Text(Card(window)));
            window.UpdateLayout();
            Assert.True(new Rect(window.ClientSize).Contains(new Rect(Card(window).TranslatePoint(default, window)!.Value, Card(window).Bounds.Size)));
            Press(window, Key.Left, PhysicalKey.ArrowLeft);
            Assert.Equal(3, Rows(window).Count);
            Press(window, Key.Escape, PhysicalKey.Escape);
            await Until(() => vm.CanPickSessionModel && agent.Canceled == 3);
            Assert.Empty(agent.Writes);
        }
        finally { window.Close(); }
    }

    private static Popup Popover(MainWindow window) => window.FindControl<Popup>("ModelPopover")!;
    private static Border Card(MainWindow window) => window.FindControl<Border>("ModelPopoverCard")!;
    private static TextBox Search(MainWindow window) => window.FindControl<TextBox>("ModelSearch")!;
    private static Button Tab(MainWindow window, string name) => window.FindControl<Button>(name)!;
    private static string Label(Button row) => Text(row)[0];

    private static List<Button> Rows(MainWindow window)
    {
        window.UpdateLayout();
        return Card(window).GetVisualDescendants().OfType<Button>()
            .Where(b => b.Classes.Contains("model-choice") && b.IsEffectivelyVisible).ToList();
    }

    private static List<string> Checked(MainWindow window) =>
        Rows(window).Where(r => r.Classes.Contains("selected")).Select(Label).ToList();

    private static List<string> Text(Visual root) =>
        root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToList();

    private static async Task OpenPopoverAsync(MainWindow window)
    {
        Click(window, window.FindControl<Button>("ChatModelButton")!);
        await Until(() => Popover(window).IsOpen && window.FindControl<Border>("ModelTabs")!.IsEffectivelyVisible);
    }

    private static void Press(MainWindow window, Key key, PhysicalKey physical)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, null);
        window.KeyRelease(key, RawInputModifiers.None, physical, null);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(MainWindow window, Control control)
    {
        window.UpdateLayout();
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static async Task Until(Func<bool> done, [CallerArgumentExpression(nameof(done))] string? what = null)
    {
        for (var i = 0; i < 150 && !done(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(done(), what);
    }

    private static async Task<(WorkspaceViewModel, MainWindow)> OpenAsync(Accounts agent, double width = 1200, double height = 800)
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(agent, "fixture", default);
        await vm.HistoryLoaded;
        var window = new MainWindow { Width = width, Height = height, DataContext = vm };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        return (vm, window);
    }

    private sealed class Accounts : IAgentSession, ITurnSession, ISessionModelSession
    {
        public string? PinnedConversation => "mine";
        public SessionModelRoute? Override { get; set; }
        public string? Failing { get; set; }
        public bool Hold { get; init; }
        public int Canceled { get; private set; }
        public List<string> Lists { get; } = [];
        public List<SessionModelChoice> Writes { get; } = [];

        private SessionModelStatus Status() => new(Override ?? new("work", "gpt-mid"), Override, null)
        {
            Default = new(null, "work", "OpenAI", "gpt-mid"),
            ConfiguredTiers = [new("premium", "work", "OpenAI", "gpt-big"), new("standard", "work", "OpenAI", "gpt-mid")],
            Accounts = [new("work", "openai", "OpenAI"), new("claude", "anthropic", "Anthropic"), new("home", "", "Anthropic")]
        };

        public Task<SessionModelOffer> ReadSessionModelAsync(string id, string workDir, CancellationToken token) =>
            Task.FromResult(new SessionModelOffer(Status(), true, (choice, _) =>
            {
                Writes.Add(choice);
                Override = choice.Pin ?? (choice.Tier is { } tier ? new("work", "gpt-mid", tier) : null);
                return Task.FromResult(Status());
            }, async (account, stop) =>
            {
                Lists.Add(account);
                if (Hold)
                {
                    try { await Task.Delay(Timeout.Infinite, stop); }
                    finally { Canceled++; }
                }
                await Task.Yield();
                if (account == Failing) return CloudModelCatalogResult.Unavailable;
                return new(account switch
                {
                    "work" => [Model("gpt-big", "GPT big"), Model("gpt-mini", "GPT mini"), Model("gpt-voice", "No Tools", CloudModelCapability.Unsupported)],
                    "claude" => [Model("claude-opus", "Claude Opus"), Model("claude-sonnet", "Claude Sonnet")],
                    _ => [Model("claude-opus", "Claude Opus")]
                }, false);
            }));

        private static CloudModelSummary Model(string id, string name, CloudModelCapability tools = CloudModelCapability.Unknown) =>
            new(id, name, 0, default, tools, default, default, [], false, "", "", null, null);

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            yield break;
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("mine", "Mine", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
