using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace Cercano.Desktop;

/// Zoom for the whole main window. A layout transform hosts the window's content, so text,
/// icons and panes reflow in the scaled space and hit tests need no special handling.
/// The preview's own Fit/100%/zoom setting is separate and never changed here.
public partial class MainWindow
{
    private const int MinimumZoom = 50, MaximumZoom = 200, ZoomStep = 10;
    private const double HeaderHeight = 34, NativeButtonsWidth = 84, SettingsMenuWidth = 266, RecapHeight = 150;

    private readonly ScaleTransform zoomTransform = new(1, 1);
    private int zoomPercent = 100; // Whole percents, so steps never accumulate rounding error.

    private double AppScale => zoomPercent / 100d;

    // Popups live in their own top level. Let menus, drop-downs and tooltips follow their target's scale.
    // Tooltips and flyouts create theirs in code, but every popup gets its child before it opens.
    static MainWindow()
    {
        Popup.ChildProperty.Changed.AddClassHandler<Popup>((popup, _) =>
            popup.SetCurrentValue(Popup.InheritsTransformProperty, true));
        FollowOwners(); // DialogZoom.cs: owned dialogs use the same scale.
    }

    private void InitializeAppZoom()
    {
        var content = (Control)Content!;
        Content = null;
        Content = new LayoutTransformControl { LayoutTransform = zoomTransform, Child = content };

        var primary = OperatingSystem.IsMacOS() ? "Cmd" : "Ctrl";
        var help = (StackPanel)HelpSettings.Parent!;
        help.Children.Insert(help.Children.IndexOf(HelpSettings) + 1, new TextBlock
        {
            Name = "HelpZoom",
            TextWrapping = TextWrapping.Wrap,
            Text = $"Zoom the whole window: {primary}+plus (or {primary}+=) enlarges, {primary}+minus reduces, and {primary}+0 returns to 100%. " +
                $"Keypad plus and minus also work. Each step is {ZoomStep}%, from {MinimumZoom}% to {MaximumZoom}%. The preview’s own zoom setting does not change."
        });

        // Tunnel: the chords work from the editor, Settings, Help and open popups.
        AddHandler(KeyDownEvent, ZoomKeyDown, RoutingStrategies.Tunnel);
        SizeChanged += (_, _) => FitZoomedChrome();
        PageHost.Children.CollectionChanged += (_, _) => FitSettingsPages(); // Pages are created on first use.
    }

    private void ZoomKeyDown(object? sender, KeyEventArgs e)
    {
        // "+" is Shift+= on many keyboards, so Shift is accepted for that key only.
        var shifted = e.KeyModifiers == (DesktopShortcuts.Primary | KeyModifiers.Shift);
        if (e.Handled || e.KeyModifiers != DesktopShortcuts.Primary && !(shifted && e.Key == Key.OemPlus)) return;
        int? percent = e.Key switch
        {
            Key.OemPlus or Key.Add => zoomPercent + ZoomStep,
            Key.OemMinus or Key.Subtract => zoomPercent - ZoomStep,
            Key.D0 => 100,
            _ => null
        };
        if (percent is not { } next) return;
        e.Handled = true;
        SetZoom(next);
    }

    private void SetZoom(int percent)
    {
        percent = Math.Clamp(percent, MinimumZoom, MaximumZoom);
        if (percent == zoomPercent) return;
        zoomPercent = percent;
        zoomTransform.ScaleX = zoomTransform.ScaleY = AppScale;
        FitZoomedChrome();
        applyPaneLayout();
        ZoomChanged(); // AppZoomSettings.cs: remember the level and rescale owned dialogs.
    }

    // Fixed sizes that suit the 800x650 minimum window give way only when zoom leaves less room than that.
    private void FitZoomedChrome()
    {
        var width = ClientSize.Width / AppScale;
        var height = ClientSize.Height / AppScale;
        var header = AppHeader.Children.OfType<Grid>().Single();
        // The macOS window buttons do not scale: keep their physical space clear at every zoom.
        if (OperatingSystem.IsMacOS())
        {
            MainSurface.RowDefinitions[0].Height = new GridLength(HeaderHeight / Math.Min(1, AppScale));
            header.Margin = new Thickness(NativeButtonsWidth / AppScale, 0, 8, 0);
        }
        // The wordmark yields to the header buttons.
        header.Children.OfType<StackPanel>().First().Children.OfType<StackPanel>().Single().IsVisible = width >= 600;
        SettingsRoot.ColumnDefinitions[0].Width = new GridLength(Math.Clamp(width * .4, 160, SettingsMenuWidth));
        FitSettingsPages();
        // The chat list and Settings button come before the recap.
        var recap = Math.Min(RecapHeight, (height - 202) * .35);
        SidebarRecap.ClipToBounds = true;
        SidebarRecap.Height = SidebarRecapHeight(recap); // RecapFold.cs: a folded recap keeps only its header.
        ModelPopoverCard.MaxWidth = Math.Max(0, width - 16);
        PreviewOverlayCard.Margin = new Thickness(
            Math.Clamp((width - 560) * .3, 12, 72), Math.Clamp((height - 400) * .176, 12, 44));
    }

    // Settings rows have fixed-width fields. Below the page width of the minimum window, keep that width and scroll.
    private void FitSettingsPages()
    {
        const double narrowest = PaneLayout.MinimumWindowWidth - SettingsMenuWidth - 1;
        var narrow = ClientSize.Width / AppScale - SettingsRoot.ColumnDefinitions[0].Width.Value - 1 < narrowest;
        foreach (var page in PageHost.Children.OfType<ScrollViewer>())
        {
            if (page.Content is not Control content) continue;
            content.Width = narrow ? narrowest - content.Margin.Left - content.Margin.Right : double.NaN;
            page.HorizontalScrollBarVisibility = narrow ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        }
    }
}
