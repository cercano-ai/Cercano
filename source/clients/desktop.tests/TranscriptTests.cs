using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Xunit;
using Xunit.Abstractions;

namespace Cercano.Desktop.Tests;

public sealed class TranscriptTests(ITestOutputHelper output)
{
    [Fact]
    public void CompletedRowsFreezeAndDuplicatePagesAreAtomic()
    {
        var rows = new TranscriptRows();
        var live = new TranscriptRow("live", TranscriptKind.Assistant, "", true);
        rows.Append(live);
        var changes = new List<string?>();
        live.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        rows.AppendDelta("live", "one");
        rows.AppendDelta("live", " two", complete: true);
        Assert.False(live.IsStreaming);
        Assert.Equal("one two", live.Text);
        Assert.Equal(["Text", "Text", "IsStreaming"], changes);
        Assert.Throws<InvalidOperationException>(() => rows.AppendDelta("live", "!"));
        Assert.Throws<ArgumentException>(() => rows.Prepend([new("old", TranscriptKind.User, ""), live]));
        Assert.Equal(1, rows.Count);
        Assert.Same(live, rows[0]);
    }

    [Fact]
    public void MixedHistoryPreservesAnchorAndOnlyUpdatesRealizedStream()
    {
        AppBuilder.Configure<DesktopApp>().UseStandardRuntimePlatformSubsystem()
            .UseSkia().UseHarfBuzz().UseWindowingSubsystem(() => { }, "test")
            .SetupWithoutStarting();
        var panel = new TranscriptControl();
        var presenter = new ScrollContentPresenter { Content = panel, CanVerticallyScroll = true };
        presenter.UpdateChild();
        void Layout(double width = 560)
        {
            presenter.InvalidateMeasure();
            presenter.Measure(new Size(width, 600));
            presenter.Arrange(new Rect(0, 0, width, 600));
            Assert.InRange(panel.RealizedCount, 1, 16);
            Assert.Equal(panel.RealizedCount, panel.Children.Count);
        }
        var rows = panel.Rows;
        rows.Append(new("live", TranscriptKind.Assistant, "hello", true));
        Layout();
        Assert.Equal(1, panel.RealizedCount);
        var kinds = Enum.GetValues<TranscriptKind>();
        rows.Prepend(Enumerable.Range(0, 9999).Select(i => new TranscriptRow(i.ToString(), kinds[i % kinds.Length],
            string.Concat(Enumerable.Repeat("wrapped text ", i % 11 + 1)) + (i % 3 == 0 ? "\nsecond line" : ""))));
        Layout();
        Assert.Equal(10000, rows.Count);
        Assert.True(panel.ViewsCreated < 20);
        Assert.True(panel.Children.Select(c => c.Bounds.Height).Distinct().Count() > 1);
        output.WriteLine($"10k: realized {panel.RealizedCount}, created {panel.ViewsCreated}");
        presenter.Offset = new(0, 1000);
        Layout();
        Assert.False(panel.Following);
        Assert.Equal("10", panel.Anchor!.Value.Id);
        panel.ScrollToRow(5000, 13);
        Layout();
        var anchor = panel.Anchor;
        Assert.Equal(("5000", 13d), anchor!.Value);
        var anchored = panel.Children.Single(c => c.Bounds.Y - c.Margin.Top == -13);
        var created = panel.ViewsCreated;
        rows.Prepend([new("older", TranscriptKind.Code, new string('x', 4000))]);
        rows.AppendDelta("live", " offscreen");
        Layout();
        Assert.Equal(anchor, panel.Anchor);
        Assert.Contains(anchored, panel.Children);
        Assert.Equal(-13, anchored.Bounds.Y - anchored.Margin.Top);
        Assert.Equal(created, panel.ViewsCreated);
        Assert.Equal(0, panel.ViewUpdates);
        Layout(320);
        Assert.Equal(anchor, panel.Anchor);
        panel.JumpToLatest();
        Layout();
        var initialHeight = panel.Children.Max(c => c.Bounds.Y + c.Bounds.Height);
        var initialCount = panel.RealizedCount;
        var before = panel.RowMeasures;
        created = panel.ViewsCreated;
        var timer = Stopwatch.StartNew();
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            rows.AppendDelta("live", " more");
            Layout();
        }
        bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        timer.Stop();
        output.WriteLine($"100 chunks: {panel.ViewUpdates} updates, {panel.RowMeasures - before} row measures, {bytes} bytes, {timer.Elapsed.TotalMilliseconds:F1} ms");
        Assert.True(panel.RealizedCount < initialCount);
        Assert.Equal(initialHeight, panel.Children.Max(c => c.Bounds.Y + c.Bounds.Height));
        Assert.Equal(100, panel.ViewUpdates);
        Assert.Equal(101, rows.TextUpdates);
        Assert.Equal(created, panel.ViewsCreated);
        Assert.Equal(100, panel.RowMeasures - before);
        Assert.Equal(panel.Extent.Height - panel.Viewport.Height, panel.Offset.Y, 3);

        // Keep the layout scenarios under the same Avalonia application setup.
        VerifyChatBookmarks();
    }

    private static void VerifyChatBookmarks()
    {
        var vm = new WorkspaceViewModel();
        var a = new ChatSummary("a", "First", "", "");
        var b = new ChatSummary("b", "Second", "", "");
        var presenter = new ScrollContentPresenter { CanVerticallyScroll = true };
        TranscriptControl OpenPanel()
        {
            var panel = new TranscriptControl(vm.Transcript);
            presenter.Content = panel;
            presenter.UpdateChild();
            return panel;
        }
        void Layout()
        {
            presenter.InvalidateMeasure();
            presenter.Measure(new Size(400, 150));
            presenter.Arrange(new Rect(0, 0, 400, 150));
        }
        static IEnumerable<TranscriptRow> Page(string prefix) => Enumerable.Range(0, 20)
            .Select(i => new TranscriptRow($"{prefix}-{i}", TranscriptKind.User, "saved message"));

        vm.Selected = a;
        var oldRows = vm.Transcript;
        oldRows.Prepend(Page("older"));
        var first = OpenPanel();
        first.ScrollToRow(3, 7);
        oldRows.Prepend(Page("oldest"));
        Layout();
        Assert.Equal(("older-3", 7d), first.Anchor!.Value);

        vm.Selected = b;
        vm.Transcript.Prepend(Page("other"));
        var second = OpenPanel();
        Assert.True(second.Following);
        second.ScrollToRow(4, 9);

        vm.Selected = a;
        Assert.NotSame(oldRows, vm.Transcript);
        var delayed = OpenPanel();
        vm.Transcript.Prepend(Page("recent"));
        Layout();
        Assert.True(delayed.Following);
        Assert.Null(delayed.Anchor);
        vm.Transcript.Prepend(Page("older"));
        Layout();
        Assert.Equal(("older-3", 7d), delayed.Anchor!.Value);
        Assert.Contains(delayed.Children, c => c.Bounds.Y - c.Margin.Top == -7);

        vm.Selected = b;
        vm.Transcript.Prepend(Page("other"));
        var alreadyLoaded = OpenPanel();
        Layout();
        Assert.Equal(("other-4", 9d), alreadyLoaded.Anchor!.Value);

        vm.Selected = a;
        var scrolledFirst = OpenPanel();
        vm.Transcript.Prepend(Page("recent"));
        Layout();
        presenter.Offset = new Vector(0, 0);
        Layout();
        Assert.Equal(("recent-0", 0d), scrolledFirst.Anchor!.Value);
        vm.Transcript.Prepend(Page("older"));
        Layout();
        Assert.Equal(("recent-0", 0d), scrolledFirst.Anchor!.Value);

        scrolledFirst.JumpToLatest();
        vm.Selected = b;
        vm.Selected = a;
        vm.Transcript.Prepend(Page("recent"));
        var tail = OpenPanel();
        Layout();
        Assert.True(tail.Following);
        Assert.Null(tail.Anchor);
    }
}
