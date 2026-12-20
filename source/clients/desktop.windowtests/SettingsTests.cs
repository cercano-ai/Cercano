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
    public async Task PageSwitchCancelsPeriodReadAndBackKeepsSelection()
    {
        using var agent = new Metrics();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(agent, "fixture", default);
        var window = new MainWindow { DataContext = vm };
        window.Show();
        void Click(Button button)
        {
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
        }
        Button Page(string name) => window.FindControl<StackPanel>("SettingsMenu")!.Children.OfType<Button>().Single(b => Equals(b.Content, name));
        try
        {
            var settings = window.FindControl<Button>("SettingsButton")!;
            Click(settings);
            Click(Page("Token metrics"));
            var host = window.FindControl<Grid>("PageHost")!;
            var period = Assert.Single(host.GetVisualDescendants().OfType<ComboBox>());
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
            Assert.Same(period, Assert.Single(host.GetVisualDescendants().OfType<ComboBox>()));
        }
        finally { window.Close(); }
    }

    private sealed class Metrics : IAgentSession, IUsageSession
    {
        public string? Preset;
        public CancellationToken Pending;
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
