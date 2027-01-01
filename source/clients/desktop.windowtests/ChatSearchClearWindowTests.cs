using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Xunit;
using static Cercano.Desktop.WindowTests.SidebarRowHoverWindowTests;

namespace Cercano.Desktop.WindowTests;

public sealed class ChatSearchClearWindowTests
{
    [AvaloniaFact]
    public async Task CircledXAppearsWithTextAndClearsBackToTheNormalListKeepingFocus()
    {
        using var session = new Session();
        using var lifetime = new CancellationTokenSource();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "search-clear-test", lifetime.Token);
        var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
        window.Show();
        try
        {
            Park(window);
            var search = Named<TextBox>(window, "ChatSearch");
            var clear = Named<Button>(window, "ChatSearchClear");
            var before = Entries(window);
            Assert.Contains(before, e => e.ProjectKey == "/synthetic/project" && e.Collapsed); // Normal, folded list.
            Assert.DoesNotContain(before, e => e.Chat?.Id == "alpha");
            Assert.False(clear.IsEffectivelyVisible);

            Click(window, search);
            window.KeyTextInput("alpha");
            Settle(window);
            Assert.Equal("alpha", model.Query);
            Assert.Contains(Entries(window), e => e.Chat?.Id == "alpha");
            Assert.DoesNotContain(Entries(window), e => e.Chat?.Id == "beta");
            Assert.NotEqual(before, Entries(window));
            Assert.True(clear.IsEffectivelyVisible);
            Assert.Equal("Clear chat search", AutomationProperties.GetName(clear));
            Assert.Equal("Clear chat search", ToolTip.GetTip(clear));

            // Inside the field's right edge, and beside (not over) the typed text.
            var field = InWindow(window, search);
            var button = InWindow(window, clear);
            Assert.True(field.Contains(button), $"{button} must sit inside {field}");
            Assert.True(field.Right - button.Right <= 12, "The button hugs the field's right edge.");
            var text = InWindow(window, Assert.Single(search.GetVisualDescendants().OfType<TextPresenter>()));
            Assert.True(text.Right <= button.X, $"Text {text} must not run under {button}");

            // Vector icon drawn with a named palette brush.
            var icon = Assert.IsType<Path>(clear.Content);
            Assert.True(icon.TryFindResource("Muted", icon.ActualThemeVariant, out var muted));
            Assert.Same(muted, icon.Stroke);
            Assert.IsAssignableFrom<IBrush>(icon.Stroke);

            Click(window, clear);
            Assert.Equal("", model.Query);
            Assert.Equal("", search.Text ?? "");
            Assert.False(clear.IsEffectivelyVisible);
            Assert.True(search.IsFocused);
            Assert.Equal(before, Entries(window));
        }
        finally
        {
            lifetime.Cancel();
            window.Close();
        }
    }

    private static SidebarEntry[] Entries(Window window) =>
        Named<ListBox>(window, "ChatList").Items.OfType<SidebarEntry>().ToArray();

    private static void Click(Window window, Control control)
    {
        var point = InWindow(window, control).Center;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Settle(window);
    }

    private sealed class Session : IAgentSession
    {
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token)
        {
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult<IReadOnlyList<ChatSummary>>([
                new("alpha", "Alpha planning notes", "/synthetic/project", "", now),
                new("beta", "Beta review", "/synthetic/project", "", now.AddMinutes(-5))
            ]);
        }

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
