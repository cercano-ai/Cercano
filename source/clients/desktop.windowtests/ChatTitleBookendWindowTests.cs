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
