using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// The header shows the chat title between mirrored shade bookends: "░▒▓ TITLE ▓▒░".
// Only the display is decorated; the title text, selection, name and rename data stay plain.
public sealed class ChatTitleBookendWindowTests
{
    [AvaloniaFact]
    public void TitleIsWrappedInMirroredShadeBookendsWithoutDecoratingTheTitle()
    {
        const string title = "LUNIE – SHADOW NEUTRAL TEXTURE";
        var model = new WorkspaceViewModel { Selected = new("lunie", title, "", "") };
        var window = Show(model);
        try
        {
            var (lead, chat, trail) = Parts(window);
            Assert.Equal("░▒▓ ", lead.Text);
            Assert.Equal(" ▓▒░", trail.Text);
            Assert.Equal("░▒▓ " + title + " ▓▒░", lead.Text + chat.Text + trail.Text);
            Assert.Equal(title, chat.Text);
            Assert.Equal(title, model.Title);
            Assert.Equal(title, model.Selected!.Title);
            Assert.DoesNotContain("▓", AutomationProperties.GetName(chat) ?? "");
            Assert.False(lead.IsHitTestVisible);
            Assert.False(trail.IsHitTestVisible);
            Assert.Equal(AccessibilityView.Raw, AutomationProperties.GetAccessibilityView(lead));
            Assert.Equal(AccessibilityView.Raw, AutomationProperties.GetAccessibilityView(trail));

            foreach (var part in new[] { lead, trail })
            {
                Assert.Equal(chat.FontSize, part.FontSize);
                Assert.Equal(chat.FontFamily, part.FontFamily);
                Assert.Equal(window.Resources["Cyan"], part.Foreground);
            }
            Assert.Equal(window.Resources["Cyan"], chat.Foreground);
            Palette.Apply(window, "daylight");
            Assert.Equal(window.Resources["Cyan"], lead.Foreground);
            Assert.Equal(window.Resources["Cyan"], trail.Foreground);

            // Bookends hug the title: lead, title and trail sit edge to edge on one line.
            var header = window.FindControl<Grid>("AppHeader")!;
            double Left(Control c) => c.TranslatePoint(default, header)!.Value.X;
            Assert.Equal(Left(lead) + lead.Bounds.Width, Left(chat), 1);
            Assert.Equal(Left(chat) + chat.Bounds.Width, Left(trail), 1);
            var wordmark = window.GetVisualDescendants().OfType<TextBlock>().Single(t =>
                t.Classes.Contains("wordmark") && t.Text?.Trim() == "CERCANO");
            Assert.Equal(window.Resources["Orange"], wordmark.Foreground);
            Assert.True(Left(lead) >= Left(wordmark) + wordmark.Bounds.Width - 0.5);
            Assert.Equal(34, header.Bounds.Height);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void LongTitleEllipsizesInsideTheBookendsWithoutClippingThem()
    {
        var longTitle = string.Concat(Enumerable.Repeat("Lunie shadow neutral texture ", 30));
        var model = new WorkspaceViewModel { Selected = new("long", longTitle, "", "") };
        var window = Show(model, PaneLayout.MinimumWindowWidth);
        try
        {
            var (lead, chat, trail) = Parts(window);
            Assert.Equal(longTitle, chat.Text);
            Assert.True(Assert.Single(chat.TextLayout.TextLines).HasCollapsed);
            Assert.False(Assert.Single(lead.TextLayout.TextLines).HasCollapsed);
            Assert.False(Assert.Single(trail.TextLayout.TextLines).HasCollapsed);
            Assert.True(trail.Bounds.Width >= trail.DesiredSize.Width - 0.5);

            var header = window.FindControl<Grid>("AppHeader")!;
            var help = window.FindControl<Button>("HelpButton")!;
            var trailRight = trail.TranslatePoint(new Point(trail.Bounds.Width, 0), header)!.Value.X;
            var rightSide = help.GetVisualAncestors().OfType<StackPanel>().First();
            Assert.True(trailRight <= rightSide.TranslatePoint(default, header)!.Value.X + 0.5,
                "The trailing bookend overlaps the header buttons.");
            Assert.Equal(chat.TranslatePoint(new Point(chat.Bounds.Width, 0), header)!.Value.X,
                trail.TranslatePoint(default, header)!.Value.X, 1);
        }
        finally { window.Close(); }
    }

    // The bookended title is centered on the whole 34 DIP bar (including the space reserved for the
    // native window buttons), not on the room between the wordmark and the buttons, at any width.
    [AvaloniaTheory]
    [InlineData(1440, false)]
    [InlineData(1440, true)]
    [InlineData(PaneLayout.MinimumWindowWidth, false)]
    [InlineData(PaneLayout.MinimumWindowWidth, true)]
    public void BookendedTitleIsCenteredOnTheFullBarWithoutOverlappingTheSides(double width, bool longTitle)
    {
        var title = longTitle ? string.Concat(Enumerable.Repeat("Lunie shadow neutral texture ", 30)) : "Alpha";
        var window = Show(new WorkspaceViewModel { Selected = new("c", title, "", "") }, width);
        try
        {
            var (lead, chat, trail) = Parts(window);
            var header = window.FindControl<Grid>("AppHeader")!;
            double Left(Control c) => c.TranslatePoint(default, header)!.Value.X;
            double Right(Control c) => Left(c) + c.Bounds.Width;
            Assert.Equal(width, header.Bounds.Width);
            // Layout rounding snaps odd widths to whole DIPs, so allow half a DIP from the bar's center.
            var center = (Left(lead) + Right(trail)) / 2;
            Assert.True(Math.Abs(center - header.Bounds.Width / 2) <= 0.5, $"Title center {center} is not the bar center {header.Bounds.Width / 2}.");

            // The side groups keep their places and the bookends never reach them.
            var toggle = window.FindControl<Control>("ProjectsToggle")!;
            Assert.Equal(OperatingSystem.IsMacOS() ? 84 : 8, Left(toggle), 1);
            var help = window.FindControl<Button>("HelpButton")!;
            var rightSide = help.GetVisualAncestors().OfType<StackPanel>().First();
            Assert.Equal(width - 8, Right(rightSide), 1);
            var leftSide = toggle.GetVisualAncestors().OfType<StackPanel>().First();
            Assert.True(Left(lead) >= Right(leftSide) - 0.5, $"Lead {Left(lead)} overlaps the wordmark ending at {Right(leftSide)}.");
            Assert.True(Right(trail) <= Left(rightSide) + 0.5, $"Trail {Right(trail)} overlaps the buttons at {Left(rightSide)}.");

            // Bookends stay whole and hug the title; only a long title ellipsizes between them.
            Assert.Equal(Right(lead), Left(chat), 1);
            Assert.Equal(Right(chat), Left(trail), 1);
            Assert.False(Assert.Single(lead.TextLayout.TextLines).HasCollapsed);
            Assert.False(Assert.Single(trail.TextLayout.TextLines).HasCollapsed);
            Assert.Equal(longTitle, Assert.Single(chat.TextLayout.TextLines).HasCollapsed);
            Assert.Equal(title, chat.Text);
            foreach (var part in new Control[] { lead, chat, trail })
                Assert.True(Math.Abs(part.TranslatePoint(default, header)!.Value.Y + part.Bounds.Height / 2 - 17) <= 2.5);
            Assert.Equal(17, chat.TranslatePoint(default, header)!.Value.Y + chat.Bounds.Height / 2, 0.5);
            Assert.Equal(34, header.Bounds.Height);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void BookendsFollowTheChatTitleVisibilityAndInputPulseInk()
    {
        var model = new WorkspaceViewModel { Selected = new("a", "Alpha", "", "") };
        var window = Show(model);
        try
        {
            var (lead, chat, trail) = Parts(window);
            var header = window.FindControl<Grid>("AppHeader")!;
            header.Classes.Add("input-pending");
            window.UpdateLayout();
            Assert.Equal(window.Resources["Strong"], chat.Foreground);
            Assert.Equal(window.Resources["Strong"], lead.Foreground);
            Assert.Equal(window.Resources["Strong"], trail.Foreground);
            header.Classes.Remove("input-pending");
            Assert.Equal(window.Resources["Cyan"], lead.Foreground);

            window.FindControl<Grid>("SettingsRoot")!.IsVisible = true;
            window.UpdateLayout();
            Assert.False(chat.IsEffectivelyVisible);
            Assert.False(lead.IsEffectivelyVisible);
            Assert.False(trail.IsEffectivelyVisible);
        }
        finally { window.Close(); }
    }

    private static (TextBlock Lead, SelectableTextBlock Chat, TextBlock Trail) Parts(Window window) => (
        Assert.IsType<TextBlock>(window.FindControl<Control>("ChatTitleLead")),
        Assert.IsType<SelectableTextBlock>(window.FindControl<Control>("ChatTitle")),
        Assert.IsType<TextBlock>(window.FindControl<Control>("ChatTitleTrail")));

    private static MainWindow Show(WorkspaceViewModel model, double width = 1440)
    {
        var window = new MainWindow { DataContext = model, Width = width };
        Palette.Apply(window, Palette.Names[0]);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        return window;
    }
}
