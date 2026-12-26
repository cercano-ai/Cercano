using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class TranscriptWheelFollowTests
{
    [AvaloniaTheory]
    [InlineData(1.0)] // Mouse wheel
    [InlineData(0.1)] // Small trackpad movement
    public void WheelUpInOverflowingChatStaysPutWhenMoreTextStreams(double delta)
    {
        var rows = new TranscriptRows();
        for (int i = 0; i < 40; i++)
            rows.Append(new TranscriptRow($"r{i}", TranscriptKind.User, $"Message {i}\nSecond line\nThird line"));
        rows.Append(new TranscriptRow("live", TranscriptKind.Assistant, "Streaming start", streaming: true));
        var view = new HistoryView { DataContext = rows };
        var window = new Window { Width = 640, Height = 480, Content = view };
        Palette.Apply(window, "cr4k3r_j4x");
        try
        {
            window.Show();
            Settle(window);
            var transcript = Assert.IsType<TranscriptControl>(view.Content);
            Assert.True(transcript.Following);
            var tail = transcript.Offset.Y;

            var center = new Point(window.Width / 2, window.Height / 2);
            window.MouseMove(center);
            window.MouseWheel(center, new Vector(0, delta));
            Settle(window);
            Assert.False(transcript.Following);
            Assert.True(transcript.Offset.Y < tail);
            var anchor = transcript.Anchor;

            rows.AppendDelta("live", "\nMore streamed text");
            Settle(window);
            Assert.Equal(anchor, transcript.Anchor);
        }
        finally
        {
            window.Close();
        }
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }
}
