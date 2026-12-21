using Avalonia;
using Avalonia.VisualTree;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class SettingsTests
{
    [AvaloniaFact]
    public void ShortcutAndEscapeKeepDraftAndEditor()
    {
        var vm = new WorkspaceViewModel { Draft = "keep this" };
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            var editor = window.FindControl<ChatEditor>("Composer")!;
            var box = Assert.IsAssignableFrom<TextBox>(editor.Child);
            box.Focus();
            var mods = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
            window.KeyPressQwerty(PhysicalKey.Comma, mods);
            window.KeyReleaseQwerty(PhysicalKey.Comma, mods);
            var settings = window.FindControl<Grid>("SettingsRoot")!;
            Assert.True(settings.IsVisible);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Assert.False(settings.IsVisible);
            Assert.Same(box, editor.Child);
            Assert.Equal("keep this", vm.Draft);
        }
        finally { window.Close(); }
    }
    [AvaloniaFact]
    public void SidebarScrollsToLastPageAtMinimumHeight()
    {
        var window = new MainWindow { Height = 650, DataContext = new WorkspaceViewModel() };
        window.Show();
        try
        {
            ClickButton(window, window.FindControl<Button>("SettingsButton")!);
            var sidebar = window.FindControl<ScrollViewer>("SettingsSidebar")!;
            var menu = window.FindControl<StackPanel>("SettingsMenu")!;
            var context = Assert.Single(menu.Children.OfType<Button>(), button => Equals(button.Content, "Context"));
            Assert.Same(menu, sidebar.Content);
            Assert.True(sidebar.Extent.Height > sidebar.Viewport.Height);
            context.BringIntoView();
            window.UpdateLayout();
            Assert.True(sidebar.Offset.Y > 0);
            var point = context.TranslatePoint(new Avalonia.Point(context.Bounds.Width / 2, context.Bounds.Height / 2), window);
            Assert.True(point.HasValue);
            window.MouseMove(point.Value);
            window.MouseDown(point.Value, MouseButton.Left);
            window.MouseUp(point.Value, MouseButton.Left);
            Assert.Equal("Settings  /  Context", window.FindControl<TextBlock>("SettingsTitle")!.Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task PageSwitchCancelsPeriodReadAndBackKeepsSelection()
    {
        using var agent = new Metrics();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(agent, "fixture", default);
        var window = new MainWindow { DataContext = vm };
        window.Show();
        void Click(Button button) => ClickButton(window, button);
        Button Page(string name) => window.FindControl<StackPanel>("SettingsMenu")!.Children.OfType<Button>().Single(b => Equals(b.Content, name));
        ComboBox Period() => Assert.Single(Assert.Single(PageHost(window).GetVisualDescendants()
            .OfType<UsageSettings>(), page => page.IsEffectivelyVisible).GetVisualDescendants().OfType<ComboBox>());
        try
        {
            var settings = window.FindControl<Button>("SettingsButton")!;
            Click(settings);
            Click(Page("Token metrics"));
            var period = Period();
            period.SelectedIndex = 2;
            Assert.Equal("30d", agent.Preset);
            var pending = agent.Pending;
            Assert.False(pending.IsCancellationRequested);
            Click(Page("Context"));
            Assert.True(pending.IsCancellationRequested);
            Click(Page("Token metrics"));
            Assert.Equal(2, period.SelectedIndex);
            Click(window.FindControl<Button>("BackButton")!);
            Assert.True(agent.Pending.IsCancellationRequested);
            Assert.True(window.FindControl<Grid>("WorkspaceGrid")!.IsVisible);
            Click(settings);
            Assert.Same(period, Period());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public Task ReviewBypassNamesAgentAndAllClientsAndCancelDoesNotWrite() =>
        WithGeneralSettingsAsync((window, agent) =>
        {
            ReviewBypass(window, agent);
            var confirmation = string.Join("\n", PageHost(window).GetVisualDescendants().OfType<TextBlock>()
                .Where(text => text.IsEffectivelyVisible).Select(text => text.Text));
            Assert.Contains(agent.Address, confirmation);
            Assert.Contains("all clients", confirmation, StringComparison.OrdinalIgnoreCase);

            ClickButton(window, ApprovalButton(window, "Cancel"));
            AssertNoApprovalWrites(agent);
            Assert.Equal("strict", agent.ApprovalMode);
            Assert.DoesNotContain(PageHost(window).GetVisualDescendants().OfType<Button>(),
                button => button.IsEffectivelyVisible && button.IsEffectivelyEnabled && Equals(button.Content, "Confirm change"));
        });

    [AvaloniaFact]
    public Task ConfirmBypassRechecksThenWritesOnceAndReadsBack() =>
        WithGeneralSettingsAsync((window, agent) =>
        {
            ReviewBypass(window, agent);
            var beforeConfirm = agent.ApprovalCalls.Count;

            ClickButton(window, ApprovalButton(window, "Confirm change"));

            Assert.Equal(new[] { "read:strict", "write:bypass", "read:bypass" }, agent.ApprovalCalls.Skip(beforeConfirm));
            Assert.Equal("bypass", agent.ApprovalMode);
        });

    [AvaloniaFact]
    public Task ConcurrentApprovalChangeBeforeConfirmPreventsWrite() =>
        WithGeneralSettingsAsync((window, agent) =>
        {
            ReviewBypass(window, agent);
            agent.ApprovalMode = "permissive";
            var beforeConfirm = agent.ApprovalCalls.Count;

            ClickButton(window, ApprovalButton(window, "Confirm change"));

            Assert.Contains("read:permissive", agent.ApprovalCalls.Skip(beforeConfirm));
            AssertNoApprovalWrites(agent);
            Assert.Equal("permissive", agent.ApprovalMode);
        });

    private static async Task WithGeneralSettingsAsync(Action<MainWindow, Metrics> test)
    {
        using var agent = new Metrics();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(agent, agent.Address, default);
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            ClickButton(window, window.FindControl<Button>("SettingsButton")!);
            test(window, agent);
        }
        finally { window.Close(); }
    }

    private static void ReviewBypass(MainWindow window, Metrics agent)
    {
        var mode = Assert.Single(PageHost(window).GetVisualDescendants().OfType<ComboBox>(),
            box => box.IsEffectivelyVisible && box.Name == "ApprovalMode");
        Assert.True(mode.IsEffectivelyEnabled);
        Assert.Equal(0, mode.SelectedIndex);
        Assert.Contains("read:strict", agent.ApprovalCalls);
        mode.SelectedIndex = 2;
        AssertNoApprovalWrites(agent);

        ClickButton(window, ApprovalButton(window, "Review change"));
        AssertNoApprovalWrites(agent);
        Assert.True(ApprovalButton(window, "Confirm change").IsEffectivelyEnabled);
    }

    private static Grid PageHost(MainWindow window) => window.FindControl<Grid>("PageHost")!;

    private static Button ApprovalButton(MainWindow window, string label) =>
        Assert.Single(PageHost(window).GetVisualDescendants().OfType<Button>(),
            button => button.IsEffectivelyVisible && Equals(button.Content, label));

    private static void ClickButton(MainWindow window, Button button)
    {
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        window.UpdateLayout();
    }

    private static void AssertNoApprovalWrites(Metrics agent) =>
        Assert.DoesNotContain(agent.ApprovalCalls, call => call.StartsWith("write:", StringComparison.Ordinal));

    private sealed class Metrics : IAgentSession, IUsageSession, IApprovalSession
    {
        public string? Preset;
        public CancellationToken Pending;
        public string Address => "fixture-agent.example:7319";
        public string ApprovalMode { get; set; } = "strict";
        public List<string> ApprovalCalls { get; } = [];
        public Task<string> ReadApprovalAsync(CancellationToken token)
        {
            ApprovalCalls.Add($"read:{ApprovalMode}");
            return Task.FromResult(ApprovalMode);
        }
        public Task<bool> WriteApprovalAsync(string mode, CancellationToken token)
        {
            ApprovalCalls.Add($"write:{mode}");
            ApprovalMode = mode;
            return Task.FromResult(true);
        }
        public Task<Agent.GetTokenMetricsResponse> ReadTokenMetricsAsync(string preset, CancellationToken token)
        {
            Preset = preset;
            Pending = token;
            return preset == "30d" ? new TaskCompletionSource<Agent.GetTokenMetricsResponse>().Task : Task.FromResult(new Agent.GetTokenMetricsResponse());
        }
        public Task<Agent.GetContextUsageResponse> ReadContextUsageAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
