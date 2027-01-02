using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.WindowTests;

// Rendered footer for a saved chat this window does not own: recorded usage
// uses the existing meter, and history-only estimates render as an approximate
// count without a bar. Switching chats never leaves the previous value.
public sealed class SavedContextMeterWindowTests
{
    [AvaloniaFact]
    public async Task SavedReadingUsesMeterAndEstimateShowsApproximateCount()
    {
        using var session = new Saved();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "fixture", default);
        var window = new MainWindow { DataContext = model, Width = 1200, Height = 760 };
        window.Show();
        try
        {
            model.Selected = model.Chats.Single(chat => chat.Id == "saved");
            await Settle(window, () => model.HasContextMeter);
            var group = window.FindControl<StackPanel>("ContextMeterGroup")!;
            var texts = group.Children.OfType<TextBlock>().ToList();
            Assert.True(group.IsEffectivelyVisible);
            Assert.Equal("▰▰▱▱▱▱▱▱", texts[1].Text);
            Assert.True(texts[1].IsVisible);
            Assert.Equal("27.8k", texts[2].Text);
            Assert.Equal("/ 128k", texts[3].Text);
            Assert.StartsWith("Saved reading · stale", ToolTip.GetTip(group) as string);
            Assert.Contains("recorded ", ToolTip.GetTip(group) as string);
            Assert.Contains("Saved reading", AutomationProperties.GetName(group));

            model.Selected = model.Chats.Single(chat => chat.Id == "raw");
            Assert.NotEqual("27.8k", model.ContextUsed);
            await Settle(window, () => model.HasContextMeter);
            Assert.False(texts[1].IsVisible);
            Assert.Equal("~412k", texts[2].Text);
            Assert.Equal("tokens (approx.)", texts[3].Text);
            Assert.StartsWith("Approximate", ToolTip.GetTip(group) as string);

            model.Selected = model.Chats.Single(chat => chat.Id == "empty");
            await Settle(window, () => session.Reads.Contains("empty"));
            Assert.False(group.IsVisible);
            Assert.Null(ToolTip.GetTip(group));
        }
        finally { window.Close(); }
    }

    private static async Task Settle(MainWindow window, Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(5);
            Dispatcher.UIThread.RunJobs();
        }
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Assert.True(condition());
    }

    private sealed class Saved : IAgentSession, IUsageSession
    {
        internal readonly List<string> Reads = [];
        public Task<Wire.GetContextUsageResponse> ReadContextUsageAsync(string id, CancellationToken token)
        {
            Reads.Add(id);
            return Task.FromResult(id switch
            {
                "saved" => new Wire.GetContextUsageResponse
                {
                    UsageSource = "snapshot", TokensUsed = 27800, EstimatedRequestTokens = 27800, ModelMax = 128000,
                    ContextWindowKnown = true, UsageStale = true, UsageComputedAt = 1_700_000_000
                },
                "raw" => new Wire.GetContextUsageResponse
                {
                    UsageSource = "none", RawTokens = 412000, ModelMax = 128000, ContextWindowKnown = true
                },
                _ => new Wire.GetContextUsageResponse { UsageSource = "none", ModelMax = 128000, ContextWindowKnown = true },
            });
        }
        public Task<Wire.GetTokenMetricsResponse> ReadTokenMetricsAsync(string preset, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>(
            [new("saved", "Saved", "", ""), new("raw", "Imported", "", ""), new("empty", "Empty", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
