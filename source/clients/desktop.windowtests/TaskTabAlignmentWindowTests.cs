using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Tab strip vertical alignment: Main and task titles share a baseline, and the
// title, spinner/accessory and close × are visually centered on the inset
// divider, identically for active and inactive tabs (the 2 DIP underline is
// reserved on every tab, so activation never shifts anything).
public class TaskTabAlignmentWindowTests
{
    private const double Tolerance = 1.0;

    [AvaloniaFact]
    public async Task MainTaskTitleSpinnerCloseAndDividerShareOneVisualCenter()
    {
        using var feed = new Feed();
        var (vm, window) = await OpenAsync(feed);
        try
        {
            await feed.PublishAsync(Snapshot("task1", "Review the layout"));
            await feed.PublishAsync(Snapshot("task2", "Second", "safe_paused"));
            await feed.PublishAsync(new() { SnapshotComplete = true });
            await Until(() => TaskTabButtons(window).Count == 2 && window.TaskTabTickerRunning);
            vm.AdvanceTaskTabFrame(DateTimeOffset.FromUnixTimeMilliseconds(0));
            window.UpdateLayout();

            var log = new List<string>();
            var states = new List<Probe>();
            // Main active, then task 1 active: nothing may move between states.
            states.Add(Measure(window, "main-active", log));
            Click(window, TaskTabButtons(window)[0]);
            Assert.True(vm.TaskTabs[0].IsActive);
            vm.AdvanceTaskTabFrame(DateTimeOffset.FromUnixTimeMilliseconds(0));
            window.UpdateLayout();
            states.Add(Measure(window, "task1-active", log));
            File.WriteAllLines(Path.Combine(Path.GetTempPath(), "cercano-tab-alignment.txt"), log);

            foreach (var p in states)
            {
                Assert.True(Math.Abs(p.MainBaseline - p.TitleBaseline) <= Tolerance,
                    $"{p.Name}: Main baseline {p.MainBaseline:F2} vs task baseline {p.TitleBaseline:F2}");
                Assert.True(Math.Abs(p.MainBaseline - p.InactiveTitleBaseline) <= Tolerance,
                    $"{p.Name}: Main baseline {p.MainBaseline:F2} vs inactive task baseline {p.InactiveTitleBaseline:F2}");
                foreach (var (label, center) in new[]
                         {
                             ("Main ink", p.MainInk), ("task ink", p.TitleInk),
                             ("spinner ink", p.SpinnerInk), ("close ink", p.CloseInk)
                         })
                    Assert.True(Math.Abs(center - p.Divider) <= 1.5,
                        $"{p.Name}: {label} center {center:F2} vs divider {p.Divider:F2}\n{string.Join("\n", log)}");
            }
            var (a, b) = (states[0], states[1]);
            Assert.Equal(a.TitleBaseline, b.InactiveTitleBaseline, 0.01); // task1 inactive → active
            Assert.Equal(a.MainBaseline, b.MainBaseline, 0.01);
            Assert.Equal(a.CloseInk, b.CloseInk, 0.6);
            Assert.Equal(a.SpinnerInk, b.SpinnerInk, 0.6);
            Assert.Equal(a.Divider, b.Divider, 0.01);
            Assert.Equal(a.TabHeight, b.TabHeight, 0.01);
            Assert.Equal(a.MainHeight, b.MainHeight, 0.01);
            Assert.Equal(new Thickness(0, 0, 0, 2), TaskTabButtons(window)[1].BorderThickness); // reserved underline
            // Main and every task tab share one height and underline row, whatever the accessory glyph.
            var mainBox = Box(window, MainButton(window));
            Assert.All(TaskTabButtons(window), t =>
            {
                Assert.Equal(mainBox.Height, t.Bounds.Height, 0.01);
                Assert.Equal(mainBox.Bottom, Box(window, t).Bottom, 0.01);
            });
        }
        finally { window.Close(); }
    }

    private sealed record Probe(string Name, double MainBaseline, double TitleBaseline, double InactiveTitleBaseline,
        double MainInk, double TitleInk, double SpinnerInk, double CloseInk, double Divider, double TabHeight, double MainHeight);

    private static Probe Measure(MainWindow window, string name, List<string> log)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var main = MainButton(window);
        var tab = TaskTabButtons(window)[0];
        var other = TaskTabButtons(window)[1];
        var close = CloseButtons(window)[0];
        var divider = window.GetVisualDescendants().OfType<Border>().First(x => x.Classes.Contains("tab-divider"));
        var mainText = main.GetVisualDescendants().OfType<TextBlock>().First();
        var title = Title(tab);
        var otherTitle = Title(other);
        var spinner = tab.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("tab-accessory"));
        var closeText = close.GetVisualDescendants().OfType<TextBlock>().First();

        using var frame = window.CaptureRenderedFrame()!;
        var px = Pixels(frame);
        var bg = px.At(Box(window, divider).TopLeft + new Point(-1.5, -6));
        var underline = (int)Math.Round(2 * px.Scale);
        var r = new
        {
            MainBase = Baseline(window, mainText), TitleBase = Baseline(window, title), OtherBase = Baseline(window, otherTitle),
            MainInk = Ink(px, Box(window, mainText), bg, underline), TitleInk = Ink(px, Box(window, title), bg, underline),
            SpinInk = SpinnerInk(window, spinner, bg, underline), CloseInk = Ink(px, Box(window, closeText), bg, underline),
        };
        var div = Box(window, divider);
        void Row(string n, Visual v) { var bx = Box(window, v); log.Add($"{name} {n,-12} top={bx.Top:F2} h={bx.Height:F2} center={bx.Center.Y:F2}"); }
        Row("main-btn", main); Row("main-text", mainText); Row("tab-btn", tab); Row("title", title);
        Row("spinner", spinner); Row("close-btn", close); Row("close-text", closeText); Row("divider", divider);
        log.Add($"{name} baselines main={r.MainBase:F2} task1={r.TitleBase:F2} task2={r.OtherBase:F2}");
        log.Add($"{name} ink(top..bottom) main={r.MainInk} title={r.TitleInk} spinner='{spinner.Text}' {r.SpinInk} close={r.CloseInk} divider-center={div.Center.Y:F2}");
        return new(name, r.MainBase, r.TitleBase, r.OtherBase,
            r.MainInk.Center, r.TitleInk.Center, r.SpinInk.Center, r.CloseInk.Center, div.Center.Y, tab.Bounds.Height, main.Bounds.Height);
    }

    private readonly record struct InkSpan(double Top, double Bottom)
    {
        public double Center => (Top + Bottom) / 2;
        public override string ToString() => $"{Top:F2}..{Bottom:F2} c={Center:F2}";
    }

    // Vertical ink extent of glyph pixels inside a box (rows differing from background).
    private static InkSpan Ink(PixelGrid px, Rect box, Color bg, int skipBottomRows)
    {
        int top = int.MaxValue, bottom = int.MinValue;
        var (x0, x1) = ((int)(box.Left * px.Scale), (int)(box.Right * px.Scale));
        var (y0, y1) = ((int)(box.Top * px.Scale), (int)(box.Bottom * px.Scale));
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
            {
                var c = px.Raw(x, y);
                if (Math.Abs(c.R - bg.R) + Math.Abs(c.G - bg.G) + Math.Abs(c.B - bg.B) <= 90) continue;
                top = Math.Min(top, y); bottom = Math.Max(bottom, y + 1);
                break;
            }
        Assert.True(top != int.MaxValue, $"no ink in {box}");
        return new(top / px.Scale, bottom / px.Scale);
    }

    // Braille frames light different dots, so take the union over every frame (the whole cell).
    private static InkSpan SpinnerInk(MainWindow window, TextBlock spinner, Color bg, int underline)
    {
        var vm = (WorkspaceViewModel)window.DataContext!;
        double top = double.MaxValue, bottom = double.MinValue;
        for (var frame = 0; frame < TaskTabAccessories.Frames.Length; frame++)
        {
            vm.AdvanceTaskTabFrame(DateTimeOffset.FromUnixTimeMilliseconds(80L * frame));
            window.UpdateLayout();
            using var shot = window.CaptureRenderedFrame()!;
            var ink = Ink(Pixels(shot), Box(window, spinner), bg, underline);
            (top, bottom) = (Math.Min(top, ink.Top), Math.Max(bottom, ink.Bottom));
        }
        vm.AdvanceTaskTabFrame(DateTimeOffset.FromUnixTimeMilliseconds(0));
        window.UpdateLayout();
        return new(top, bottom);
    }

    private static double Baseline(MainWindow window, TextBlock text) =>
        Box(window, text).Top + text.Padding.Top + text.TextLayout.Baseline;

    private static TextBlock Title(Button tab) =>
        tab.GetVisualDescendants().OfType<TextBlock>().First(t => !t.Classes.Contains("tab-accessory"));

    private static Rect Box(MainWindow window, Visual v)
    {
        var p = v.TranslatePoint(new Point(0, 0), window)!.Value;
        return new Rect(p, v.Bounds.Size);
    }

    private sealed record PixelGrid(byte[] Data, int Width, int Stride, double Scale)
    {
        public Color At(Point p) => Raw((int)(p.X * Scale), (int)(p.Y * Scale));
        public Color Raw(int x, int y)
        {
            var i = y * Stride + x * 4;
            return Color.FromRgb(Data[i + 2], Data[i + 1], Data[i]); // BGRA
        }
    }

    private static PixelGrid Pixels(WriteableBitmap frame)
    {
        using var buffer = frame.Lock();
        var data = new byte[buffer.RowBytes * buffer.Size.Height];
        System.Runtime.InteropServices.Marshal.Copy(buffer.Address, data, 0, data.Length);
        return new(data, buffer.Size.Width, buffer.RowBytes, buffer.Size.Width / frame.Size.Width);
    }

    private static async Task<(WorkspaceViewModel, MainWindow)> OpenAsync(Feed feed)
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "fixture", feed.Lifetime);
        vm.Selected = Assert.Single(vm.Chats);
        await vm.HistoryLoaded;
        var window = new MainWindow { Width = 1200, Height = 800, DataContext = vm };
        window.Show();
        window.MouseMove(new Point(5, 790));
        return (vm, window);
    }

    private static Agent.TaskSubscriptionEvent Snapshot(string id, string task, string status = "running") => new()
    {
        Task = new()
        {
            ParentId = "parent", TaskId = id, ChildId = "child-" + id, Status = status,
            Task = task, SupportsOwnedStop = true
        }
    };

    private static List<Button> TaskItems(MainWindow window, Func<Button, bool> pick)
    {
        window.UpdateLayout();
        return window.GetVisualDescendants().OfType<ItemsControl>()
            .Where(i => ReferenceEquals(i.ItemsSource, (window.DataContext as WorkspaceViewModel)?.TaskTabs) ||
                        i.ItemsSource is TaskTab[])
            .SelectMany(i => i.GetVisualDescendants().OfType<Button>())
            .Where(b => pick(b) && b.IsEffectivelyVisible).ToList();
    }

    private static List<Button> TaskTabButtons(MainWindow window) => TaskItems(window, b => b.Classes.Contains("tab"));

    private static List<Button> CloseButtons(MainWindow window) =>
        TaskItems(window, b => AutomationProperties.GetName(b) == "Close task tab");

    private static Button MainButton(MainWindow window) =>
        window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Main");

    private static void Click(MainWindow window, Button button)
    {
        window.UpdateLayout();
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        window.MouseMove(new Point(5, 790)); // park so hover never tints the probe
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 150 && !done(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(done());
    }

    private sealed class Feed : IAgentSession, ITurnSession, ITaskFeed, IOwnedTaskStop
    {
        private readonly CancellationTokenSource lifetime = new();
        private readonly Channel<(Agent.TaskSubscriptionEvent Event, TaskCompletionSource Seen)> updates =
            Channel.CreateUnbounded<(Agent.TaskSubscriptionEvent, TaskCompletionSource)>();
        public CancellationToken Lifetime => lifetime.Token;
        public string? PinnedConversation => "parent";

        public async IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            await foreach (var (item, seen) in updates.Reader.ReadAllAsync(token))
            {
                yield return item;
                seen.TrySetResult();
            }
        }

        public async Task PublishAsync(Agent.TaskSubscriptionEvent item)
        {
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await updates.Writer.WriteAsync((item, seen));
            for (var i = 0; i < 150 && !seen.Task.IsCompleted; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(20);
            }
            Assert.True(seen.Task.IsCompleted);
        }

        public Task<Agent.StopOwnedTaskResponse> StopOwnedTaskAsync(Agent.StopOwnedTaskRequest request, CancellationToken token) =>
            Task.FromResult(new Agent.StopOwnedTaskResponse { Requested = true });
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("parent", "Parent", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
            AsyncEnumerable.Empty<HistoryPage>();
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { lifetime.Cancel(); lifetime.Dispose(); }
    }
}
