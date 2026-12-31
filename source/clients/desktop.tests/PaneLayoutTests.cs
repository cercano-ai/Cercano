using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class PaneLayoutTests
{
    [Theory]
    [InlineData(1440, true, true)]
    [InlineData(1158, true, true)]
    [InlineData(1157, false, true)]
    [InlineData(889, false, true)]
    [InlineData(888, false, false)]
    [InlineData(PaneLayout.MinimumWindowWidth, false, false)]
    public void AutomaticLayoutCollapsesProjectsBeforePreview(double width, bool projects, bool preview)
    {
        var layout = new PaneLayout();
        var sizes = layout.Measure(width);

        Assert.Equal(projects, sizes.ProjectsVisible);
        Assert.Equal(preview, sizes.PreviewVisible);
        Assert.Equal(projects ? 3 : 0, sizes.ProjectsSplitterWidth);
        Assert.Equal(preview ? 3 : 0, sizes.PreviewSplitterWidth);
        Assert.Equal(462, sizes.EditorMinimum);
        Assert.Equal(new PaneSizes(266, 424, 462), layout.Measure(1440));
    }

    [Theory]
    [InlineData(SidePane.Projects)]
    [InlineData(SidePane.Preview)]
    public void ManualHideSurvivesResizeAndShowingAgainCanRestoreAutomaticLayout(SidePane pane)
    {
        var layout = new PaneLayout();
        layout.Toggle(pane, 1440);
        Assert.False(IsVisible(layout.Measure(1440), pane));
        Assert.False(IsVisible(layout.Measure(800), pane));
        Assert.False(IsVisible(layout.Measure(1600), pane));

        layout.Toggle(pane, 1600);
        Assert.True(IsVisible(layout.Measure(1600), pane));
        Assert.False(IsVisible(layout.Measure(800), pane));
        Assert.True(IsVisible(layout.Measure(1440), pane));
    }

    [Fact]
    public void ManualShowTakesPriorityOverAnAutomaticPane()
    {
        var layout = new PaneLayout();
        layout.Toggle(SidePane.Projects, 1000);

        Assert.Equal(new PaneSizes(266, 0, 462), layout.Measure(1000));
        Assert.Equal(new PaneSizes(266, 0, 462), layout.Measure(800));
        Assert.Equal(new PaneSizes(266, 424, 462), layout.Measure(1440));

        layout.Toggle(SidePane.Projects, 1000);
        Assert.Equal(new PaneSizes(0, 424, 462), layout.Measure(1000));
    }

    [Fact]
    public void BothPanesCanBeOpenedManuallyAtTheMinimumWindowWidth()
    {
        var layout = new PaneLayout();
        const double width = PaneLayout.MinimumWindowWidth;
        layout.Toggle(SidePane.Preview, width);
        Assert.Equal(new PaneSizes(0, 335, 462), layout.Measure(width));

        layout.Toggle(SidePane.Projects, width);
        var sizes = layout.Measure(width);
        Assert.Equal(new PaneSizes(220, 298, 276), sizes);
        Assert.Equal(width, sizes.EditorMinimum + sizes.ProjectsWidth + sizes.PreviewWidth
            + sizes.ProjectsSplitterWidth + sizes.PreviewSplitterWidth);
        Assert.Equal(new PaneSizes(266, 424, 462), layout.Measure(1440));
    }

    [Fact]
    public void SplitterWidthsReturnAfterAutomaticCollapseManualHideAndTemporaryClamping()
    {
        var layout = new PaneLayout();
        layout.RememberWidth(SidePane.Projects, 320);
        layout.RememberWidth(SidePane.Preview, 500);
        var saved = new PaneSizes(320, 500, 462);
        Assert.Equal(saved, layout.Measure(1440));

        Assert.Equal(new PaneSizes(220, 470, 462), layout.Measure(1158));
        Assert.Equal(new PaneSizes(0, 424, 462), layout.Measure(889));
        Assert.Equal(new PaneSizes(0, 0, 462), layout.Measure(800));
        Assert.Equal(saved, layout.Measure(1440));

        layout.Toggle(SidePane.Projects, 1440);
        layout.Toggle(SidePane.Preview, 1440);
        Assert.Equal(new PaneSizes(0, 0, 462), layout.Measure(1440));
        layout.Toggle(SidePane.Preview, 1440);
        layout.Toggle(SidePane.Projects, 1440);
        Assert.Equal(saved, layout.Measure(1440));
    }

    [Fact]
    public void PaneShownLastWinsWhenZoomLeavesNoRoomForBoth()
    {
        var layout = new PaneLayout();
        layout.Toggle(SidePane.Projects, 400);
        Assert.Equal((true, false), (layout.Measure(400).ProjectsVisible, layout.Measure(400).PreviewVisible));
        layout.Toggle(SidePane.Preview, 400);
        Assert.Equal((false, true), (layout.Measure(400).ProjectsVisible, layout.Measure(400).PreviewVisible));
        // Both return once the minimum widths fit again.
        Assert.Equal((true, true), (layout.Measure(800).ProjectsVisible, layout.Measure(800).PreviewVisible));
    }

    private static bool IsVisible(PaneSizes sizes, SidePane pane) =>
        pane == SidePane.Projects ? sizes.ProjectsVisible : sizes.PreviewVisible;

    [Fact]
    public void AutomaticRevealShowsWidthHiddenPreviewButNotUserHidden()
    {
        var layout = new PaneLayout();
        layout.RevealUnlessHidden(SidePane.Preview, 800);
        Assert.True(layout.Measure(800).PreviewVisible); // hidden only for width

        var hidden = new PaneLayout();
        hidden.Toggle(SidePane.Preview, 1440);
        hidden.RevealUnlessHidden(SidePane.Preview, 1440);
        Assert.False(hidden.Measure(1440).PreviewVisible); // the user's choice wins
    }
}
