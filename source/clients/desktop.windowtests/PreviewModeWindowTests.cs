using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Google.Protobuf;
using SkiaSharp;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class PreviewModeWindowTests
{
    [AvaloniaTheory]
    [InlineData("close")]
    [InlineData("backdrop")]
    [InlineData("escape")]
    public Task ImageClickOpensAnOverlayAndEveryDismissalRestoresTheSplit(string how) => Run(async f =>
    {
        await f.OpenImage();
        var composer = f.Composer;
        composer.Text = "draft in progress";
        composer.Focus();
        var pane = f.Get<Grid>("PreviewPane").Bounds;
        f.Click(f.PreviewImage);
        await f.Until(() => f.Overlay.IsVisible);
        f.Layout();

        Assert.True(f.Get<Border>("PreviewBackdrop").Bounds.Size == f.Window.ClientSize);
        var card = f.Get<Border>("PreviewOverlayCard");
        Assert.Equal(f.Window.ClientSize.Width / 2, card.Bounds.Center.X, tolerance: 1);
        Assert.Equal(f.Window.ClientSize.Height / 2, card.Bounds.Center.Y, tolerance: 1);
        Assert.True(card.Bounds.Width > pane.Width * 2);
        Assert.Equal(pane, f.Get<Grid>("PreviewPane").Bounds);
        Assert.True(f.Get<Grid>("PreviewPane").IsEffectivelyVisible);
        Assert.False(f.Get<Control>("MainSurface").IsEnabled);
        Assert.Same(f.Get<Button>("PreviewOverlayClose"), f.Focused);
        await f.Until(() => f.Get<ImageSurface>("OverlayImage").GetVisualDescendants().OfType<Image>().Single().Source != null);
        f.Capture("overlay-image");

        if (how == "close") f.Click(f.Get<Button>("PreviewOverlayClose"));
        else if (how == "backdrop") f.ClickAt(new Point(20, 400));
        else f.Escape();
        Assert.False(f.Overlay.IsVisible);
        Assert.True(f.Get<Control>("MainSurface").IsEnabled);
        Assert.Same(composer, f.Focused);
        Assert.Equal("draft in progress", f.Model.Draft);
        Assert.Equal(pane, f.Get<Grid>("PreviewPane").Bounds);
        Assert.Null(f.Get<ImageSurface>("OverlayImage").Block);
    });

    [AvaloniaFact]
    public Task DocumentClickOpensAtTheSamePlaceWithoutMovingTheSplitView() => Run(async f =>
    {
        await f.OpenDocument();
        var scroll = f.DocumentScroll("DocumentPreview");
        scroll.Offset = new Vector(0, 900);
        f.Layout();
        f.ClickAt(f.BodyPoint());
        await f.Until(() => f.Overlay.IsVisible);
        f.Layout();
        var large = f.DocumentScroll("OverlayDocument");
        Assert.True(large.Offset.Y > 300, $"{large.Offset}");
        f.Capture("overlay-document");
        large.Offset = new Vector(0, 40);
        f.Layout();
        f.Escape();
        f.Layout();
        Assert.Equal(900, scroll.Offset.Y);
        Assert.Equal(900, f.Model.PreviewDocument!.Offset.Y);
    });

    [AvaloniaFact]
    public Task SelectingDocumentTextNeverOpensTheOverlay() => Run(async f =>
    {
        await f.OpenDocument();
        var text = f.BodyText();
        var start = text.TranslatePoint(new Point(2, 8), f.Window)!.Value;
        f.Window.MouseDown(start, MouseButton.Left);
        f.Window.MouseMove(start + new Point(90, 0), RawInputModifiers.LeftMouseButton);
        f.Window.MouseUp(start + new Point(90, 0), MouseButton.Left);
        await Task.Delay(400);
        f.Layout();
        Assert.False(f.Overlay.IsVisible);
        Assert.NotEqual("", text.SelectedText);

        // The click that clears the selection is not a request to enlarge either.
        f.ClickAt(start);
        await Task.Delay(400);
        Assert.False(f.Overlay.IsVisible);

        // Double-click selects a word.
        await Task.Delay(600);
        f.ClickAt(start);
        f.ClickAt(start);
        await Task.Delay(400);
        f.Layout();
        Assert.False(f.Overlay.IsVisible);
        Assert.NotEqual("", text.SelectedText);
    });

    [AvaloniaFact]
    public Task PanningAZoomedImageDoesNotOpenTheOverlay() => Run(async f =>
    {
        await f.OpenImage();
        f.Click(f.Named("Preview at 100%"));
        var scroll = f.Get<ImageSurface>("PreviewSurface").GetVisualDescendants().OfType<ScrollViewer>().Single();
        var center = scroll.TranslatePoint(new Point(200, 200), f.Window)!.Value;
        f.Window.MouseDown(center, MouseButton.Left);
        f.Window.MouseMove(center - new Point(60, 0), RawInputModifiers.LeftMouseButton);
        f.Window.MouseUp(center - new Point(60, 0), MouseButton.Left);
        await Task.Delay(100);
        f.Layout();
        Assert.Equal(60, scroll.Offset.X);
        Assert.False(f.Overlay.IsVisible);
    });

    [AvaloniaFact]
    public Task ExpandedWorkspaceUsesTheLiveChatAndStepsBackToTheSplit() => Run(async f =>
    {
        await f.OpenDocument();
        var scroll = f.DocumentScroll("DocumentPreview");
        scroll.Offset = new Vector(0, 700);
        f.Layout();
        var composer = f.Composer;
        composer.Text = "Can we compare";
        composer.CaretIndex = composer.Text.Length;
        var sidebar = f.Get<Control>("ProjectsPane").Bounds;
        var pane = f.Get<Grid>("PreviewPane").Bounds;
        var chat = f.Get<Border>("ChatPane");
        var chatBounds = chat.Bounds;
        f.Click(f.Expand);
        f.Layout();

        Assert.True(f.Window.PreviewExpanded);
        Assert.Equal(sidebar, f.Get<Control>("ProjectsPane").Bounds);
        Assert.True(f.Get<Grid>("PreviewPane").Bounds.Width > chatBounds.Width + pane.Width - 1);
        Assert.Equal(new Size(242, 48), chat.Bounds.Size);
        Assert.Equal(f.Get<Grid>("PreviewPane").Bounds.Right - 18, chat.Bounds.Right, 1);
        Assert.True(scroll.Offset.Y > 200, $"{scroll.Offset}");
        Assert.Equal("Return to split view", AutomationProperties.GetName(f.Expand));
        f.Capture("expanded-compact");

        f.Click(f.Get<Button>("ChatPill"));
        f.Layout();
        Assert.Equal(new Size(380, 400), chat.Bounds.Size);
        Assert.Same(composer, f.Composer);
        Assert.Same(composer, f.Focused);
        f.Window.KeyTextInput(" these?");
        Assert.Equal("Can we compare these?", f.Model.Draft);
        Assert.True(f.Get<Control>("MainHistory").Bounds.Height > 60, $"{f.Get<Control>("MainHistory").Bounds}");
        Assert.True(f.Inside(f.Send, chat));
        f.Capture("expanded-chat");

        f.Click(f.Get<Button>("ChatMove"));
        f.Layout();
        Assert.Equal(f.Get<Grid>("PreviewPane").Bounds.Left + 18, chat.Bounds.Left, 1);
        Assert.Equal(new Size(380, 400), chat.Bounds.Size);

        // Preview interaction minimizes; it neither collapses nor opens the overlay.
        f.ClickAt(f.BodyPoint(right: true));
        f.Layout();
        Assert.Equal(new Size(242, 48), chat.Bounds.Size);
        await Task.Delay(400);
        Assert.False(f.Overlay.IsVisible);
        Assert.True(f.Window.PreviewExpanded);

        f.Click(f.Get<Button>("ChatPill"));
        f.Escape();
        f.Layout();
        Assert.True(f.Window.PreviewExpanded);
        Assert.Equal(new Size(242, 48), chat.Bounds.Size);
        f.Escape();
        f.Layout();
        Assert.False(f.Window.PreviewExpanded);
        Assert.Equal(pane, f.Get<Grid>("PreviewPane").Bounds);
        Assert.Equal(chatBounds, chat.Bounds);
        Assert.Equal(700, scroll.Offset.Y, 1);
        Assert.Same(composer, f.Composer);
        Assert.Equal("Can we compare these?", composer.Text);
        f.Capture("split");

        f.Click(f.Expand);
        f.Click(f.Expand);
        Assert.False(f.Window.PreviewExpanded);
    });

    [AvaloniaFact]
    public Task KeyboardFocusOpensTheCompactChatAndSendsFromIt() => Run(async f =>
    {
        await f.OpenDocument();
        f.Click(f.Expand);
        f.Get<Button>("ChatPill").Focus(NavigationMethod.Tab);
        f.Layout();
        Assert.Same(f.Composer, f.Focused);
        f.Window.KeyTextInput("Compare the spacing");
        f.Press(Key.Enter, PhysicalKey.Enter);
        await f.Until(() => f.Session.Sent.Count == 1);
        Assert.Equal(("a", "Compare the spacing"), f.Session.Sent[0]);
        Assert.True(f.Window.PreviewExpanded);
    });

    [AvaloniaFact]
    public Task ApprovalIsAnnouncedButNeverAnsweredByModeChanges() => Run(async f =>
    {
        f.Session.AskPermission = true;
        await f.OpenDocument();
        f.Click(f.Expand);
        f.Model.Draft = "Do it";
        var turn = f.Model.Send();
        await f.Until(() => f.Model.CurrentPrompt != null);
        f.Layout();
        Assert.True(f.Get<Control>("ChatPillApproval").IsEffectivelyVisible);
        f.Capture("expanded-approval-compact");

        f.Click(f.Get<Button>("ChatPill"));
        f.Layout();
        var allow = f.WithText("Allow once");
        Assert.NotSame(allow, f.Focused);
        f.Capture("expanded-approval");
        f.Escape();
        f.Escape();
        f.Layout();
        Assert.False(f.Window.PreviewExpanded);
        Assert.Empty(f.Session.Decisions);
        Assert.NotNull(f.Model.CurrentPrompt);

        f.Click(f.Expand);
        f.Click(f.Get<Button>("ChatPill"));
        f.Layout();
        allow = f.WithText("Allow once");
        allow.BringIntoView();
        f.Layout();
        Assert.True(f.Inside(allow, f.Get<Border>("ChatPane")));
        f.Click(allow);
        await f.Until(() => f.Session.Decisions.Count == 1);
        Assert.Equal(("a", true), f.Session.Decisions[0]);
        f.Session.Finish.TrySetResult();
        await turn;
    });

    [AvaloniaFact]
    public Task ResizingKeepsTheChatInsideThePreview() => Run(async f =>
    {
        await f.OpenDocument();
        f.Click(f.Expand);
        f.Click(f.Get<Button>("ChatPill"));
        foreach (var size in new[] { new Size(800, 420), new Size(1440, 860), new Size(900, 500) })
        {
            (f.Window.Width, f.Window.Height) = (size.Width, size.Height);
            f.Layout();
            f.Layout();
            var chat = f.Get<Border>("ChatPane");
            Assert.True(f.Inside(chat, f.Get<Grid>("PreviewPane")), $"{size}: {chat.Bounds}");
            Assert.True(f.Inside(f.Get<Button>("ChatMinimize"), chat));
            var send = f.Send;
            send.BringIntoView();
            f.Layout();
            Assert.True(f.Inside(send, chat), $"{size}: Send is not reachable");
        }
        f.Capture("expanded-small");
        // Too narrow for a split: the preview toggle must still leave the workspace once.
        f.Click(f.Get<Button>("ChatMinimize"));
        f.Click(f.Get<Control>("PreviewToggle"));
        f.Layout();
        Assert.False(f.Window.PreviewExpanded);
        Assert.True(f.Get<Border>("ChatPane").Bounds.Width > 400);
    });

    [AvaloniaFact]
    public Task FilesAndChatsCanChangeInEitherMode() => Run(async f =>
    {
        await f.OpenDocument();
        await f.OpenImage();
        f.Composer.Text = "draft a";
        f.Click(f.PreviewImage);
        await f.Until(() => f.Overlay.IsVisible);
        f.Model.ActivatePreviewTab(f.Model.PreviewTabs[0]);
        f.Layout();
        Assert.True(f.Overlay.IsVisible);
        Assert.True(f.Get<Control>("OverlayDocument").IsVisible);
        Assert.False(f.Get<Control>("OverlayTools").IsVisible);
        f.Model.Selected = f.Model.Chats.Single(c => c.Id == "b");
        await f.Model.HistoryLoaded;
        f.Layout();
        Assert.False(f.Overlay.IsVisible);
        Assert.True(f.Get<Control>("MainSurface").IsEnabled);

        f.Model.Selected = f.Model.Chats.Single(c => c.Id == "a");
        await f.Model.HistoryLoaded;
        f.Layout();
        Assert.Equal("draft a", f.Composer.Text);
        f.Click(f.Expand);
        f.Model.ActivatePreviewTab(f.Model.PreviewTabs[1]);
        f.Layout();
        Assert.True(f.Window.PreviewExpanded);
        f.Model.ClosePreviewTab(f.Model.PreviewTabs[1]);
        f.Layout();
        Assert.True(f.Window.PreviewExpanded);
        f.Model.ClosePreviewTab(f.Model.PreviewTabs[0]);
        f.Layout();
        Assert.False(f.Window.PreviewExpanded);
        Assert.False(f.Expand.IsEnabled);
        Assert.Equal("draft a", f.Composer.Text);
    });

    [AvaloniaFact]
    public Task ClosingTheLastPreviewRestoresTheWorkspaceBackground() => Run(async f =>
    {
        Palette.Apply(f.Window, Palette.Names[0]);
        await f.OpenImage();
        var area = f.Get<Border>("PreviewImageArea");
        Assert.Equal(((Avalonia.Media.ISolidColorBrush)f.Window.Resources["Canvas"]!).Color,
            ((Avalonia.Media.ISolidColorBrush)area.Background!).Color);
        f.Model.ClosePreviewTab(Assert.Single(f.Model.PreviewTabs));
        f.Layout();
        var deep = ((Avalonia.Media.ISolidColorBrush)f.Window.Resources["Deep"]!).Color;
        Assert.Equal(new SKColor(deep.R, deep.G, deep.B),
            EmptyPreviewBackgroundWindowTests.PaneBodyPixel(f.Window, f.Get<Grid>("PreviewPane")));
    });

    [AvaloniaFact]
    public Task HelpAboveTheOverlayClosesFirst() => Run(async f =>
    {
        await f.OpenImage();
        var surface = f.Get<ImageSurface>("PreviewSurface");
        surface.Focus();
        f.Press(Key.Enter, PhysicalKey.Enter);
        Assert.True(f.Overlay.IsVisible);
        f.Press(Key.F1, PhysicalKey.F1);
        Assert.True(f.Get<Control>("HelpOverlay").IsVisible);
        f.Escape();
        Assert.False(f.Get<Control>("HelpOverlay").IsVisible);
        Assert.True(f.Overlay.IsVisible);
        Assert.False(f.Get<Control>("MainSurface").IsEnabled);
        f.Escape();
        Assert.False(f.Overlay.IsVisible);
        Assert.Same(surface, f.Focused);
    });

    [AvaloniaFact]
    public Task EscapeClosesFindBeforeLeavingTheExpandedWorkspace() => Run(async f =>
    {
        await f.OpenDocument();
        f.Click(f.Expand);
        var primary = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        f.Window.KeyPress(Key.F, primary, PhysicalKey.F, null);
        f.Window.KeyRelease(Key.F, primary, PhysicalKey.F, null);
        f.Layout();
        Assert.True(f.Get<Control>("FindBar").IsEffectivelyVisible);
        f.Escape();
        Assert.False(f.Get<Control>("FindBar").IsVisible);
        Assert.True(f.Window.PreviewExpanded);
    });

    [AvaloniaFact]
    public Task ToolbarIconsAreDistinctNamedAndTheSameSize() => Run(async f =>
    {
        await f.OpenImage();
        var buttons = new[] { "Fit preview", "Preview at 100%", "Zoom out preview", "Zoom in preview", "Expand preview" }
            .Select(f.Named).ToArray();
        Assert.All(buttons, b =>
        {
            Assert.Equal(new Size(28, 28), b.Bounds.Size);
            Assert.True(b.Focusable);
            Assert.NotNull(ToolTip.GetTip(b));
        });
        var shapes = buttons.Select(b => b.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
            .Single(p => p.IsEffectivelyVisible)).ToArray();
        Assert.All(shapes, s => Assert.NotNull(s.Stroke));
        Assert.Equal(5, shapes.Select(s => s.Data!.ToString() + s.Data.Bounds + s.Data.GetHashCode()).Distinct().Count());

        var width = f.PreviewImage.Bounds.Width;
        f.Named("Zoom in preview").Focus();
        f.Press(Key.Space, PhysicalKey.Space);
        f.Layout();
        Assert.Equal(width * 1.25, f.PreviewImage.Bounds.Width, 0);
        f.Click(f.Named("Zoom out preview"));
        f.Layout();
        Assert.Equal(width, f.PreviewImage.Bounds.Width, 0);
        f.Capture("split-image");
    });

    [AvaloniaFact]
    public Task ImageDimensionsSitInAFooterAndTheHeaderHasNoRedundantLabel() => Run(async f =>
    {
        await f.OpenImage();
        await f.Until(() => f.Model.DimensionsText != "");
        f.Layout();
        var pane = f.Get<Grid>("PreviewPane");
        Assert.DoesNotContain(pane.GetVisualDescendants().OfType<TextBlock>(),
            t => t.IsEffectivelyVisible && t.Text == "PREVIEW");
        Assert.True(f.Named("Open externally").IsEffectivelyVisible);

        var footer = f.Get<Border>("PreviewFooter");
        var dimensions = f.Get<TextBlock>("PreviewDimensions");
        Assert.True(dimensions.IsEffectivelyVisible);
        Assert.Equal("1280 × 704", dimensions.Text);
        var top = footer.TranslatePoint(default, pane)!.Value.Y;
        Assert.Equal(pane.Bounds.Height, top + footer.Bounds.Height, 1);
        Assert.InRange(footer.Bounds.Height, 16, 30);
        Assert.True(f.Inside(dimensions, footer));
        var image = f.Get<Border>("PreviewImageArea");
        Assert.True(image.TranslatePoint(default, pane)!.Value.Y + image.Bounds.Height <= top + 0.5);
        f.Capture("split-image-footer");

        // Documents keep their tabs and controls and get no empty footer.
        await f.OpenDocument();
        Assert.False(footer.IsEffectivelyVisible);
        Assert.Equal(2, f.Model.PreviewTabs.Count);
        Assert.True(f.Named("Close document tab").IsEffectivelyVisible);
        Assert.True(f.Expand.IsEffectivelyVisible);
        f.Model.ActivatePreviewTab(f.Model.PreviewTabs[0]);
        f.Layout();
        await f.Until(() => f.Model.DimensionsText != "");
        f.Layout();
        Assert.True(footer.IsEffectivelyVisible);
    });

    [AvaloniaFact]
    public Task ActualSizeGlyphInkIsVerticallyAlignedWithItsNeighbours() => Run(async f =>
    {
        await f.OpenImage();
        var names = new[] { "Fit preview", "Preview at 100%", "Zoom out preview", "Zoom in preview" };
        var split = f.InkRows(names.Append("Expand preview").Select(f.Named).ToArray());
        Assert.All(split, ink => Assert.Equal(split[0], ink));

        f.Click(f.PreviewImage);
        await f.Until(() => f.Overlay.IsVisible);
        f.Layout();
        var overlay = f.InkRows(new[] { "OverlayFit", "OverlayActualSize", "OverlayZoomOut", "OverlayZoomIn", "PreviewOverlayClose" }
            .Select(f.Get<Button>).ToArray());
        Assert.All(overlay.Take(4), ink => Assert.Equal(overlay[0], ink));
        Assert.Equal(overlay[0].Top, overlay[4].Top);
        Assert.Equal(overlay[0].Bottom, overlay[4].Bottom);
    });

    [AvaloniaFact]
    public Task SplitToolbarGlyphsMatchTheTabIconScale() => Run(async f =>
    {
        await f.OpenImage();
        var tools = new[] { "Fit preview", "Preview at 100%", "Zoom out preview", "Zoom in preview", "Expand preview" }
            .Select(f.Named).ToArray();
        // The tab-row icon scale is the active tab's "Open externally" glyph; the close is the
        // main chat tab's smaller bare × (PreviewTabParityWindowTests).
        var tab = f.InkRows([f.Named("Open externally")]).Single();
        var toolbar = f.InkRows(tools);
        var tabHeight = tab.Bottom - tab.Top + 1;
        var heights = toolbar.Select(i => i.Bottom - i.Top + 1).ToArray();
        var probe = $"ink tab={tabHeight} toolbar={string.Join(",", heights)}";
        f.CaptureToolbar();
        Assert.True(heights.All(h => h >= tabHeight - 1 && h <= tabHeight + 2), probe);
        Assert.All(toolbar, ink => Assert.Equal(toolbar[0], ink));
        Assert.All(tools, b => Assert.Equal(new Size(28, 28), b.Bounds.Size));

        f.Click(f.PreviewImage);
        await f.Until(() => f.Overlay.IsVisible);
        f.Layout();
        var overlay = f.InkRows([f.Get<Button>("OverlayFit")]).Single();
        Assert.True(overlay.Bottom - overlay.Top + 1 > tabHeight + 4, $"overlay {overlay}");
    });

    // Card = 1px border + 14px image margin on each side, plus the 44px toolbar; never below 320 × 180.
    [AvaloniaTheory]
    [InlineData(200, 120, 320, 194)]
    [InlineData(16, 16, 320, 180)]
    [InlineData(400, 300, 430, 374)]
    public Task SmallImageOverlayShrinksToTheImageWithoutUpscaling(int width, int height, double cardWidth, double cardHeight) =>
        Run(new PixelSize(width, height), async f =>
    {
        await f.OpenImage();
        var composer = f.Composer;
        composer.Focus();
        f.Click(f.PreviewImage);
        var image = await f.OpenOverlayImage();

        var card = f.Get<Border>("PreviewOverlayCard");
        Assert.Equal(new Size(width, height), image.Bounds.Size);
        Assert.Equal(new Size(cardWidth, cardHeight), card.Bounds.Size);
        Assert.Equal(f.Window.ClientSize.Width / 2, card.Bounds.Center.X, tolerance: 1);
        Assert.Equal(f.Window.ClientSize.Height / 2, card.Bounds.Center.Y, tolerance: 1);
        var area = f.Get<ImageSurface>("OverlayImage");
        var center = image.TranslatePoint(new Point(width / 2.0, height / 2.0), area)!.Value;
        Assert.Equal(area.Bounds.Width / 2, center.X, 1);
        Assert.Equal(area.Bounds.Height / 2, center.Y, 1);
        foreach (var name in new[] { "PreviewOverlayTitle", "OverlayFit", "OverlayActualSize", "OverlayZoomOut", "OverlayZoomIn", "PreviewOverlayClose" })
            Assert.True(f.Inside(f.Get<Control>(name), card), name);
        Assert.True(f.Get<Control>("PreviewOverlayTitle").Bounds.Width > 40);
        f.Capture($"overlay-small-{width}x{height}");

        f.Click(f.Get<Button>("OverlayZoomIn"));
        Assert.Equal(width * 1.25, image.Bounds.Width, 0);
        f.Click(f.Get<Button>("OverlayActualSize"));
        Assert.Equal(new Size(width, height), image.Bounds.Size);
        f.Click(f.Get<Button>("OverlayFit"));
        Assert.Equal(new Size(width, height), image.Bounds.Size);
        Assert.Equal(new Size(cardWidth, cardHeight), card.Bounds.Size);

        f.ClickAt(new Point(20, 400));
        Assert.False(f.Overlay.IsVisible);
        Assert.Same(composer, f.Focused);
    });

    [AvaloniaFact]
    public Task LargeImageOverlayFitsInsideTheWindowAndFollowsResize() => Run(new PixelSize(2400, 1600), async f =>
    {
        await f.OpenImage();
        f.Click(f.PreviewImage);
        var image = await f.OpenOverlayImage();
        var card = f.Get<Border>("PreviewOverlayCard");
        foreach (var size in new[] { new Size(1440, 860), new Size(800, 650), new Size(1200, 900) })
        {
            (f.Window.Width, f.Window.Height) = (size.Width, size.Height);
            f.Layout();
            f.Layout();
            var client = f.Window.ClientSize;
            Assert.True(card.Bounds.Left >= 72 - 0.5 && card.Bounds.Right <= client.Width - 72 + 0.5, $"{size}: {card.Bounds}");
            Assert.True(card.Bounds.Top >= 44 - 0.5 && card.Bounds.Bottom <= client.Height - 44 + 0.5, $"{size}: {card.Bounds}");
            Assert.Equal(client.Width / 2, card.Bounds.Center.X, tolerance: 1);
            Assert.Equal(client.Height / 2, card.Bounds.Center.Y, tolerance: 1);
            // Fit keeps the aspect ratio and fills one side of the image area.
            Assert.Equal(2400.0 / 1600, image.Bounds.Width / image.Bounds.Height, 2);
            var area = f.Get<ImageSurface>("OverlayImage").Bounds.Size;
            Assert.True(Math.Abs(image.Bounds.Width - area.Width) < 1 || Math.Abs(image.Bounds.Height - area.Height) < 1,
                $"{size}: image {image.Bounds} area {area}");
            Assert.True(f.Inside(f.Get<Button>("PreviewOverlayClose"), card));
        }

        // Actual size pans inside the same bounded card.
        f.Click(f.Get<Button>("OverlayActualSize"));
        Assert.Equal(new Size(2400, 1600), image.Bounds.Size);
        Assert.True(card.Bounds.Right <= f.Window.ClientSize.Width - 72 + 0.5);
        var scroll = f.Get<ImageSurface>("OverlayImage").GetVisualDescendants().OfType<ScrollViewer>().Single();
        var start = scroll.TranslatePoint(new Point(200, 200), f.Window)!.Value;
        f.Window.MouseDown(start, MouseButton.Left);
        f.Window.MouseMove(start - new Point(60, 0), RawInputModifiers.LeftMouseButton);
        f.Window.MouseUp(start - new Point(60, 0), MouseButton.Left);
        f.Layout();
        Assert.Equal(60, scroll.Offset.X);
        f.Escape();
        Assert.False(f.Overlay.IsVisible);
    });

    [AvaloniaFact]
    public Task DocumentOverlayKeepsTheFullCard() => Run(new PixelSize(16, 16), async f =>
    {
        await f.OpenImage();
        await f.OpenDocument();
        f.ClickAt(f.BodyPoint());
        await f.Until(() => f.Overlay.IsVisible);
        f.Layout();
        var client = f.Window.ClientSize;
        Assert.Equal(new Rect(72, 44, client.Width - 144, client.Height - 88), f.Get<Border>("PreviewOverlayCard").Bounds);
    });

    private static async Task Run(Func<Fixture, Task> check) => await Run(new PixelSize(1280, 704), check);

    private static async Task Run(PixelSize image, Func<Fixture, Task> check)
    {
        using var session = new Session { Image = image };
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "fixture", default);
        model.Selected = model.Chats.Single(c => c.Id == "a");
        await model.HistoryLoaded;
        var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
        window.Show();
        try
        {
            var fixture = new Fixture(window, model, session);
            fixture.Layout();
            await check(fixture);
        }
        finally
        {
            session.Finish.TrySetResult();
            window.Close();
        }
    }

    private sealed record Fixture(MainWindow Window, WorkspaceViewModel Model, Session Session)
    {
        public T Get<T>(string name) where T : Control => Assert.IsAssignableFrom<T>(Window.FindControl<T>(name));
        public Control Overlay => Get<Control>("PreviewOverlay");
        public Button Expand => Get<Button>("PreviewExpand");
        public IInputElement? Focused => Window.FocusManager!.GetFocusedElement();
        public TextBox Composer => Get<ChatEditor>("Composer").GetVisualDescendants().OfType<TextBox>().Single();
        public Image PreviewImage => Get<ImageSurface>("PreviewSurface").GetVisualDescendants().OfType<Image>().Single();
        public ScrollViewer DocumentScroll(string name) =>
            Assert.IsType<ScrollViewer>(Get<DocumentPreviewSurface>(name).Content);
        public Button Named(string name) => Assert.Single(Window.GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == name);
        public Button Send => Assert.Single(Window.GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && b.Content is string text && text.StartsWith("Send ", StringComparison.Ordinal));
        public Button WithText(string text) => Assert.Single(Window.GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && Equals(b.Content, text));

        public async Task OpenImage()
        {
            Click(Named("Preview attached image"));
            await Until(() => PreviewImage.Source != null);
            Layout();
        }

        public async Task<Image> OpenOverlayImage()
        {
            await Until(() => Overlay.IsVisible);
            var image = Get<ImageSurface>("OverlayImage").GetVisualDescendants().OfType<Image>().Single();
            await Until(() => image.Source != null);
            Layout();
            return image;
        }

        public async Task OpenDocument()
        {
            var text = string.Join("\n\n", Enumerable.Range(1, 80).Select(n =>
                $"## Section {n}\n\nParagraph {n} explains the spacing of the two modifier letters in enough words to wrap in a narrow pane."));
            Model.MarkdownDocumentReader = (_, path, _) =>
                Task.FromResult<WorkspaceDocument?>(new WorkspaceDocument(path, text, null, true));
            Model.Transcript.DevWorkDir = Path.GetFullPath("synthetic workspace");
            var row = Enumerable.Range(0, Model.Transcript.Count).Select(i => Model.Transcript[i])
                .First(r => r.Kind == TranscriptKind.Assistant);
            await Model.OpenMarkdownLinkAsync(row, "notes.md");
            Layout();
            Assert.NotNull(Model.PreviewDocument);
        }

        // A paragraph that is fully inside the visible document.
        public SelectableTextBlock BodyText()
        {
            var scroll = DocumentScroll("DocumentPreview");
            return scroll.GetVisualDescendants().OfType<SelectableTextBlock>().First(t =>
                t.TranslatePoint(default, scroll) is { Y: > 60 } && t.Bounds.Height > 20 && t.FontSize < 18);
        }

        public Point BodyPoint(bool right = false)
        {
            var text = BodyText();
            return text.TranslatePoint(new Point(right ? text.Bounds.Width - 5 : 30, 10), Window)!.Value;
        }

        public bool Inside(Control child, Control parent) =>
            child.TranslatePoint(default, parent) is { X: >= -1, Y: >= -1 } p &&
            p.X + child.Bounds.Width <= parent.Bounds.Width + 1 && p.Y + child.Bounds.Height <= parent.Bounds.Height + 1;

        public void Click(Control control) =>
            ClickAt(control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value);

        public void ClickAt(Point point)
        {
            Window.MouseMove(point);
            Window.MouseDown(point, MouseButton.Left);
            Window.MouseUp(point, MouseButton.Left);
            Layout();
        }

        public void Escape() => Press(Key.Escape, PhysicalKey.Escape);

        public void Press(Key key, PhysicalKey physical)
        {
            Window.KeyPress(key, RawInputModifiers.None, physical, null);
            Window.KeyRelease(key, RawInputModifiers.None, physical, null);
            Layout();
        }

        public async Task Until(Func<bool> done)
        {
            for (var i = 0; i < 300 && !done(); i++) await Task.Delay(10);
            Assert.True(done());
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }

        // First and last rendered rows of each button's stroke, relative to the button top.
        public (int Top, int Bottom)[] InkRows(Button[] buttons)
        {
            Window.MouseMove(new Point(0, 0));
            Layout();
            using var frame = Window.CaptureRenderedFrame()!;
            using var stream = new MemoryStream();
            frame.Save(stream, PngBitmapEncoderOptions.Default);
            using var bitmap = SKBitmap.Decode(stream.ToArray());
            return buttons.Select(b =>
            {
                var origin = b.TranslatePoint(default, Window)!.Value;
                var (x0, y0) = ((int)Math.Round(origin.X), (int)Math.Round(origin.Y));
                var background = bitmap.GetPixel(x0 + 1, y0 + 1);
                int top = int.MaxValue, bottom = int.MinValue;
                for (var y = 0; y < (int)b.Bounds.Height; y++)
                for (var x = 0; x < (int)b.Bounds.Width; x++)
                {
                    var p = bitmap.GetPixel(x0 + x, y0 + y);
                    if (Math.Abs(p.Red - background.Red) + Math.Abs(p.Green - background.Green) +
                        Math.Abs(p.Blue - background.Blue) <= 60) continue;
                    top = Math.Min(top, y);
                    bottom = Math.Max(bottom, y);
                }
                Assert.True(bottom >= top, $"{AutomationProperties.GetName(b)} painted nothing");
                return (top, bottom);
            }).ToArray();
        }

        // Opt-in crop of the split preview tab/tool row into the ignored mockups folder.
        public void CaptureToolbar()
        {
            if (Environment.GetEnvironmentVariable("CERCANO_CAPTURE_VISUALS") != "1") return;
            Window.MouseMove(new Point(0, 0));
            Layout();
            var pane = Get<Grid>("PreviewPane");
            var origin = pane.TranslatePoint(default, Window)!.Value;
            using var frame = Window.CaptureRenderedFrame()!;
            using var stream = new MemoryStream();
            frame.Save(stream, PngBitmapEncoderOptions.Default);
            using var bitmap = SKBitmap.Decode(stream.ToArray());
            var crop = new SKRectI((int)origin.X, (int)origin.Y, (int)(origin.X + pane.Bounds.Width), (int)origin.Y + 40);
            using var subset = new SKBitmap();
            Assert.True(bitmap.ExtractSubset(subset, crop));
            using var image = SKImage.FromBitmap(subset);
            using var png = image.Encode(SKEncodedImageFormat.Png, 100);
            var dir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "bin", "mockups");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "preview-toolbar-glyphs.png"), png.ToArray());
        }

        public void Capture(string name)
        {
            if (Environment.GetEnvironmentVariable("CERCANO_CAPTURE_VISUALS") != "1") return;
            Window.MouseMove(new Point(0, 0));
            Layout();
            using var frame = Window.CaptureRenderedFrame()!;
            frame.Save($"/tmp/cercano-preview-{name}.png", PngBitmapEncoderOptions.Default);
        }
    }

    private sealed class Session : IAgentSession, ITurnSession, IPromptSession
    {
        public bool AskPermission { get; set; }
        public PixelSize Image { get; init; } = new(1280, 704);
        public TaskCompletionSource Finish { get; } = new();
        public List<(string Chat, string Text)> Sent { get; } = [];
        public List<(string Chat, bool Allow)> Decisions { get; } = [];
        public string? PinnedConversation => "a";

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(
                [new("a", "Typeface design workflow", "", ""), new("b", "Spacing review", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            using var bitmap = new SKBitmap(Image.Width, Image.Height);
            bitmap.Erase(new SKColor(22, 32, 60));
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            var content = JsonSerializer.Serialize<object[]>([
                new { type = "text", text = "Show me the updated language samples." },
                new { type = "image", media_type = "image/png", image_data = Convert.ToBase64String(png.ToArray()) }]);
            yield return new(false, [
                new() { Id = id + "-user", Role = "user", ContentJson = content },
                new() { Id = id + "-reply", Role = "assistant", Content = "See [the notes](notes.md). Both marks use the same curves." }]);
        }

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            Sent.Add((id, text));
            if (AskPermission)
            {
                yield return new() { PermissionRequired = new()
                {
                    ToolName = "write_file", ArgsJson = "{\"path\":\"notes.md\"}", Disclosure = "Writes notes.md.",
                    ToolUseId = "tool-1", InputRequestId = "prompt-1", SupportsExactDecision = true,
                    DecisionProof = ByteString.CopyFrom(new byte[32])
                }};
                await Finish.Task.WaitAsync(token);
            }
            yield return new() { FinalResponse = new() };
        }

        public Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow, ByteString proof, CancellationToken token)
        {
            Decisions.Add((chat, allow));
            return Task.FromResult(true);
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
