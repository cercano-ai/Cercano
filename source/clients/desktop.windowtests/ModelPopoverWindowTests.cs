using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Grpc.Core;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// The Main chat-model chip opens a small popover under itself. A click on a choice saves it.
public class ModelPopoverWindowTests
{
    [AvaloniaFact]
    public async Task OpensUnderChipWithTiersExactModelsAndAutomaticChecked()
    {
        using var agent = new Models();
        var (vm, window) = await OpenAsync(agent);
        try
        {
            Assert.Equal("Main chat model", ToolTip.GetTip(Chip(window))); // Nothing is known before a read.
            Assert.False(Dot(window).IsEffectivelyVisible);
            await OpenPopoverAsync(window);
            Assert.Empty(window.OwnedWindows);

            var card = Card(window);
            var chip = Box(window, Chip(window));
            var box = Box(window, card);
            Assert.True(box.Top >= chip.Bottom, $"card {box} chip {chip}");
            Assert.InRange(box.Top - chip.Bottom, 0, 16);
            Assert.InRange(chip.Center.X, box.Left, box.Right);
            Assert.InRange(box.Width, 400, 410);

            var text = Text(card);
            Assert.Contains("Chat model", text);
            Assert.Contains("Main only", text);
            Assert.Contains("Applies from the next turn in this chat.", text);
            Assert.Equal(["Automatic", "Premium", "Standard", "Economy"], Rows(window).Select(r => Text(r)[0]));
            Assert.Equal(["Default routing", "gpt-big", "gpt-mid", "gpt-small"], Rows(window).Select(r => Text(r)[1]));
            Assert.Equal(["Automatic"], Checked(window));
            Assert.All(Rows(window), r => Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(r))));
            Assert.Contains("selected", AutomationProperties.GetName(Rows(window)[0]));
            var detail = Rows(window)[1].GetVisualDescendants().OfType<TextBlock>().Last();
            Assert.Equal(Resource(window, "Muted"), (detail.Foreground as ISolidColorBrush)?.Color);
            Assert.Equal("Main chat model: Automatic (default routing)", ToolTip.GetTip(Chip(window)));

            // Choosing what is already in effect only dismisses.
            Click(window, Rows(window)[0]);
            await Until(() => !Popover(window).IsOpen && vm.CanPickSessionModel);
            Assert.Empty(agent.Writes);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ClickCommitsDismissesAndMarksTheOverrideUntilAutomaticIsChosen()
    {
        using var agent = new Models();
        var (vm, window) = await OpenAsync(agent);
        try
        {
            await OpenPopoverAsync(window);
            Click(window, Rows(window)[2]);
            await Until(() => !Popover(window).IsOpen && vm.CanPickSessionModel);
            Assert.Equal(["standard"], agent.Writes);
            Assert.True(Dot(window).IsEffectivelyVisible);
            Assert.Equal("Main chat model: work / gpt-mid (set for this chat)", ToolTip.GetTip(Chip(window)));
            Assert.Equal(ToolTip.GetTip(Chip(window)), AutomationProperties.GetName(Chip(window)));

            await OpenPopoverAsync(window);
            Assert.Equal(["Standard"], Checked(window));
            Click(window, Rows(window)[0]);
            await Until(() => !Popover(window).IsOpen && vm.CanPickSessionModel);
            Assert.Equal(["standard", null], agent.Writes);
            Assert.False(Dot(window).IsEffectivelyVisible);
            Assert.Equal("Main chat model: Automatic (default routing)", ToolTip.GetTip(Chip(window)));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("gpt-other", false)] // Not one of the tiers.
    [InlineData("gpt-mid", true)]    // Two tiers use it, so the saved choice cannot name one.
    public async Task OverrideWithoutOneMatchingTierShowsItsExactModelInsteadOfGuessing(string model, bool shared)
    {
        using var agent = new Models { Override = new("work", model), SharedModel = shared };
        var (vm, window) = await OpenAsync(agent);
        try
        {
            await OpenPopoverAsync(window);
            Assert.Equal(["Current choice"], Checked(window));
            var row = Rows(window).Single(r => Text(r)[0] == "Current choice");
            Assert.Equal($"work / {model}", Text(row)[1]);
            Click(window, row);
            await Until(() => !Popover(window).IsOpen && vm.CanPickSessionModel);
            Assert.Empty(agent.Writes);
            Assert.True(Dot(window).IsEffectivelyVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("escape")]
    [InlineData("away")]
    [InlineData("chip")]
    [InlineData("settings")]
    public async Task DismissalChangesNothing(string how)
    {
        using var agent = new Models();
        var (vm, window) = await OpenAsync(agent);
        try
        {
            await OpenPopoverAsync(window);
            if (how == "escape") Press(window, Key.Escape, PhysicalKey.Escape);
            else if (how == "away") Click(window, new Point(700, 500));
            else if (how == "chip") Click(window, Chip(window));
            else window.FindControl<Button>("SettingsButton")!.Focus(); // Focus moved by a shortcut.
            await Until(() => !Popover(window).IsOpen && vm.CanPickSessionModel);
            await Task.Delay(40);
            Dispatcher.UIThread.RunJobs();
            Assert.False(Popover(window).IsOpen);
            Assert.Empty(agent.Writes);
            Assert.Equal(1, agent.Reads);
            if (how == "escape") Assert.True(Chip(window).IsFocused);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task KeyboardOpensMovesAndCommits()
    {
        using var agent = new Models();
        var (vm, window) = await OpenAsync(agent);
        try
        {
            Chip(window).Focus(NavigationMethod.Tab);
            Press(window, Key.Enter, PhysicalKey.Enter);
            await Until(() => Popover(window).IsOpen && Rows(window).Count == 4);
            Assert.True(Rows(window)[0].IsFocused);
            Press(window, Key.Up, PhysicalKey.ArrowUp);
            Assert.True(Rows(window)[3].IsFocused);
            Press(window, Key.Home, PhysicalKey.Home);
            Press(window, Key.Down, PhysicalKey.ArrowDown);
            Assert.True(Rows(window)[1].IsFocused);
            Assert.Empty(agent.Writes); // Moving never saves.
            Press(window, Key.Enter, PhysicalKey.Enter);
            await Until(() => !Popover(window).IsOpen && vm.CanPickSessionModel);
            Assert.Equal(["premium"], agent.Writes);
            Assert.True(Chip(window).IsFocused);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ErrorsStayInlineAndRetryReadsAgainWithoutResending()
    {
        using var agent = new Models { FailRead = true };
        var (vm, window) = await OpenAsync(agent);
        try
        {
            Click(window, Chip(window));
            var status = window.FindControl<TextBlock>("ModelPopoverStatus")!;
            var retry = window.FindControl<Button>("ModelRetry")!;
            await Until(() => retry.IsEffectivelyVisible);
            Assert.Contains("Could not read", status.Text);
            Assert.DoesNotContain("private", status.Text);
            agent.FailRead = false;
            Click(window, retry);
            await Until(() => Rows(window).Count == 4);
            Assert.False(status.IsEffectivelyVisible);

            agent.FailWrite = true;
            Click(window, Rows(window)[3]);
            await Until(() => retry.IsEffectivelyVisible);
            Assert.True(Popover(window).IsOpen);
            Assert.Contains("not confirmed", status.Text);
            Assert.DoesNotContain("private", status.Text);
            Assert.False(Dot(window).IsEffectivelyVisible);
            Assert.Equal("Main chat model", ToolTip.GetTip(Chip(window))); // The result is not known.
            Click(window, retry);
            await Until(() => Rows(window).Count == 4 && Rows(window)[0].IsEffectivelyEnabled);
            Assert.Equal(["economy"], agent.Writes);
            Assert.Equal(3, agent.Reads);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task OlderAgentIsReadOnly()
    {
        using var agent = new Models { Supported = false };
        var (_, window) = await OpenAsync(agent);
        try
        {
            await OpenPopoverAsync(window);
            Assert.All(Rows(window), r => Assert.False(r.IsEffectivelyEnabled));
            Assert.Contains(Text(Card(window)), t => t.StartsWith("Read only"));
            Press(window, Key.Escape, PhysicalKey.Escape);
            await Until(() => !Popover(window).IsOpen);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ChangingChatClosesThePopoverAndHidesTheOverride()
    {
        using var agent = new Models { Override = new("work", "gpt-mid") };
        var (vm, window) = await OpenAsync(agent);
        try
        {
            await OpenPopoverAsync(window);
            Assert.True(Dot(window).IsEffectivelyVisible);
            vm.Selected = vm.Chats.Single(c => c.Id == "other");
            await vm.HistoryLoaded;
            await Until(() => !Popover(window).IsOpen);
            Assert.False(vm.CanPickSessionModel);
            Assert.False(Dot(window).IsEffectivelyVisible);
            Assert.Empty(agent.Writes);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(800, 650)]
    [InlineData(1440, 860)]
    public async Task SlashCommandOpensItInsideTheWindowAndFocusReturns(double width, double height)
    {
        using var agent = new Models { LongModel = new string('m', 120) };
        var (vm, window) = await OpenAsync(agent, width, height);
        try
        {
            window.FindControl<ChatEditor>("Composer")!.Child!.Focus();
            vm.Draft = "/model";
            await vm.Submit();
            await Until(() => Popover(window).IsOpen && Rows(window).Count == 4);
            Assert.Equal("", vm.Draft);
            var box = Box(window, Card(window));
            Assert.True(new Rect(window.ClientSize).Contains(box), $"{box}");
            Assert.All(Rows(window), r => Assert.True(box.Contains(Box(window, r))));
            Press(window, Key.Escape, PhysicalKey.Escape);
            Assert.False(Popover(window).IsOpen);
            Assert.True(window.FindControl<ChatEditor>("Composer")!.IsKeyboardFocusWithin);
        }
        finally { window.Close(); }
    }

    private static Popup Popover(MainWindow window) => Assert.IsType<Popup>(window.FindControl<Popup>("ModelPopover"));
    private static Border Card(MainWindow window) => window.FindControl<Border>("ModelPopoverCard")!;
    private static Button Chip(MainWindow window) => window.FindControl<Button>("ChatModelButton")!;
    private static Control Dot(MainWindow window) => Assert.IsAssignableFrom<Control>(window.FindControl<Control>("ModelOverrideDot"));

    private static List<Button> Rows(MainWindow window)
    {
        window.UpdateLayout();
        return Card(window).GetVisualDescendants().OfType<Button>()
            .Where(b => b.Classes.Contains("model-choice") && b.IsEffectivelyVisible).ToList();
    }

    private static List<string> Checked(MainWindow window) =>
        Rows(window).Where(r => r.Classes.Contains("selected")).Select(r => Text(r)[0]).ToList();

    private static List<string> Text(Visual root) =>
        root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToList();

    private static Color? Resource(MainWindow window, string key) =>
        window.TryFindResource(key, window.ActualThemeVariant, out var value) ? (value as ISolidColorBrush)?.Color : null;

    private static Rect Box(MainWindow window, Visual v) => new(v.TranslatePoint(default, window)!.Value, v.Bounds.Size);

    private static async Task OpenPopoverAsync(MainWindow window)
    {
        Click(window, Chip(window));
        await Until(() => Popover(window).IsOpen && Rows(window).Count >= 4);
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
        Click(window, Box(window, control).Center);
    }

    private static void Click(MainWindow window, Point point)
    {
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

    private static async Task<(WorkspaceViewModel, MainWindow)> OpenAsync(Models agent, double width = 1200, double height = 800)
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

    private sealed class Models : IAgentSession, ITurnSession, ISessionModelSession
    {
        public string? PinnedConversation => "mine";
        public SessionModelRoute? Override { get; set; }
        public bool SharedModel { get; init; }
        public string? LongModel { get; init; }
        public bool Supported { get; init; } = true;
        public bool FailRead { get; set; }
        public bool FailWrite { get; set; }
        public int Reads { get; private set; }
        public List<string?> Writes { get; } = [];

        private SessionModelStatus Status() => new(Override ?? new("work", "gpt-mid"), Override,
            [new("premium", LongModel ?? "gpt-big"), new("standard", "gpt-mid"), new("economy", SharedModel ? "gpt-mid" : "gpt-small")]);

        public Task<SessionModelOffer> ReadSessionModelAsync(string id, string workDir, CancellationToken token)
        {
            Assert.Equal("mine", id);
            Reads++;
            if (FailRead) throw new RpcException(new(StatusCode.Unavailable, "private"));
            var status = Status();
            return Task.FromResult(new SessionModelOffer(status, Supported, (choice, _) =>
            {
                Writes.Add(choice.Tier);
                if (FailWrite) throw new RpcException(new(StatusCode.Unavailable, "private"));
                Override = choice.Tier == null ? null : new("work", status.Tiers!.Single(t => t!.Tier == choice.Tier)!.Model);
                return Task.FromResult(Status());
            }));
        }

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            yield break;
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("mine", "Mine", "", ""), new("other", "Other", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
