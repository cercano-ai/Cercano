using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Xunit;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace Cercano.Desktop.WindowTests;

// The organizer's unboxed controls: disclosure arrows, the ellipsis and move icons, their hover, names,
// tooltips and expanded state, and a keyboard focus ring that no ancestor clips.
public sealed partial class OrganizerEditingTests
{
    [AvaloniaTheory]
    [InlineData(PhysicalKey.Enter)]
    [InlineData(PhysicalKey.Space)]
    public async Task AdvancedIsAPlainDisclosureWithAnUnclippedFocusUnderline(PhysicalKey key)
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        OpenFromEntry(f);
        var closed = Tagged<Button>(w, "scope-advanced");
        AssertPlain(closed);
        AssertDisclosure(closed, "Advanced options", "Show advanced options", open: false);
        Assert.Equal(["Advanced"], Texts(closed));
        AssertUnderlineVisible(w, closed);

        Press(w, closed, key);
        await WaitAsync(w, () => Focused(w) is Button { Tag: "scope-advanced" });
        Assert.True(f.Model.OrganizerAdvanced);
        var open = Tagged<Button>(w, "scope-advanced");
        AssertDisclosure(open, "Advanced options", "Hide advanced options", open: true);
        AssertUnderlineVisible(w, open);

        Press(w, key);
        Assert.False(f.Model.OrganizerAdvanced);
        AssertDisclosure(Tagged<Button>(w, "scope-advanced"), "Advanced options", "Show advanced options", open: false);
    }

    // Advanced is an arrow and a plain label in every state: no box, outline, pill or fill when open,
    // hovered, pressed or keyboard focused. Keyboard focus underlines the label instead.
    [AvaloniaFact]
    public async Task AdvancedStaysAnArrowAndPlainLabelInEveryState()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        OpenFromEntry(f);
        Button Advanced() => Tagged<Button>(w, "scope-advanced");
        var problems = new List<string>();
        void Probe(string state, bool underline)
        {
            Settle(w);
            var b = Advanced();
            problems.AddRange(Drawn(b).Select(d => $"{state}: {d}"));
            var shown = UnderlineShown(b);
            if (shown != underline) problems.Add($"{state}: underline {(shown ? "shown" : "missing")}");
        }

        Probe("closed at rest", underline: false);
        Click(w, Advanced()); // the mouse alone never shows the keyboard cue
        Assert.True(f.Model.OrganizerAdvanced);
        await WaitAsync(w, () => Focused(w) is Button { Tag: "scope-advanced" });
        Probe("open after click", underline: false);
        Click(w, Advanced());
        Assert.False(f.Model.OrganizerAdvanced);
        Probe("closed after click", underline: false);

        Press(w, PhysicalKey.Tab);
        Press(w, PhysicalKey.Tab, RawInputModifiers.Shift);
        Assert.Same(Advanced(), Focused(w));
        Probe("closed keyboard focus", underline: true);
        Press(w, PhysicalKey.Enter);
        await WaitAsync(w, () => Focused(w) is Button { Tag: "scope-advanced" });
        Assert.True(f.Model.OrganizerAdvanced);
        Probe("open keyboard focus", underline: true);

        var label = Advanced().GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Advanced");
        var p = label.TranslatePoint(new Point(4, label.Bounds.Height / 2), w)!.Value;
        w.MouseMove(p);
        Probe("open hovered", underline: true);
        w.MouseDown(p, MouseButton.Left);
        Probe("open pressed", underline: true);
        w.MouseUp(p, MouseButton.Left);
        Settle(w);
        Assert.False(f.Model.OrganizerAdvanced);
        Probe("closed, still keyboard focused", underline: true);

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [AvaloniaTheory]
    [InlineData(1440, 860, 0)]
    [InlineData(800, 650, 10)] // the smallest window at full zoom
    public async Task ReviewControlsAreUnboxedNamedAndShowFocusInsideTheScroller(double width, double height, int zoom)
    {
        await using var f = await Fixture.StartAsync(width: width, height: height);
        var w = f.Window;
        w.OpenProjectOrganizer();
        Settle(w);
        for (var i = 0; i < zoom; i++) Press(w, PhysicalKey.Equal, Primary);
        Press(w, Tagged<Button>(w, "organizer-analyze"), PhysicalKey.Enter);
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Review);
        var key = f.Model.OrganizerReview!.NewGroups.Single(g => g.Name == "Billing").Key;
        AssertDisclosure(Tagged<Button>(w, $"expand:{key}"), "Chats in Billing", "Show chats", open: false);
        Assert.Equal("New · 3 chats", AutomationProperties.GetHelpText(Tagged<Button>(w, $"expand:{key}")));

        foreach (var k in new[] { PhysicalKey.Enter, PhysicalKey.Space, PhysicalKey.Space })
        {
            var before = f.Model.OrganizerReview!.Group(key)!.Expanded;
            Press(w, Tagged<Button>(w, $"expand:{key}"), k);
            Assert.Equal(!before, f.Model.OrganizerReview!.Group(key)!.Expanded);
        }
        AssertDisclosure(Tagged<Button>(w, $"expand:{key}"), "Chats in Billing", "Hide chats", open: true);

        AssertIcon(Tagged<Button>(w, $"more:{key}"), "More actions for Billing", "More actions");
        AssertIcon(Tagged<Button>(w, "move:b1"), "Move Invoice export to…", "Move chat to…");
        foreach (var tag in new[] { $"expand:{key}", $"more:{key}", "move:b1", "move:n1" })
        {
            var button = Tagged<Button>(w, tag);
            AssertUnboxed(button);
            AssertRingVisible(w, button);
        }
        var menu = Tagged<Button>(w, "move:b1");
        Press(w, menu, PhysicalKey.Space);
        Assert.True(menu.ContextMenu!.IsOpen);
        menu.ContextMenu.Close();
    }

    [AvaloniaFact]
    public async Task ClickingAnywhereOnAGroupLabelTogglesItWithoutAKeyboardRing()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        var group = f.Model.OrganizerReview!.NewGroups.First();
        Button Expand() => Tagged<Button>(w, $"expand:{group.Key}");
        await WaitAsync(w, () => Focused(w)?.Tag is string t && t.StartsWith("expand:"));

        var tint = Part(Expand(), "PART_Tint");
        var rest = ((ISolidColorBrush)Arrow(Expand()).Stroke!).Color;
        var name = Expand().GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == group.Name);
        w.MouseMove(name.TranslatePoint(new Point(4, 4), w)!.Value);
        Settle(w);
        Assert.True(tint.Opacity > 0);
        Assert.NotEqual(rest, ((ISolidColorBrush)Arrow(Expand()).Stroke!).Color);

        Click(w, name);
        Assert.True(group.Expanded);
        await WaitAsync(w, () => ReferenceEquals(Focused(w), Expand()));
        Assert.False(RingShown(Expand()));

        var arrow = Expand(); // the far right of the label area, past the text
        var far = arrow.TranslatePoint(new Point(arrow.Bounds.Width - 4, arrow.Bounds.Height / 2), w)!.Value;
        w.MouseDown(far, MouseButton.Left);
        w.MouseUp(far, MouseButton.Left);
        Settle(w);
        Assert.False(group.Expanded);
        Press(w, PhysicalKey.Tab);
        Press(w, PhysicalKey.Tab, RawInputModifiers.Shift);
        Assert.Same(Expand(), Focused(w));
        Assert.True(RingShown(Expand()));
    }

    [AvaloniaFact]
    public async Task IconsFollowThemeChanges()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        var more = Tagged<Button>(w, $"more:{f.Model.OrganizerReview!.NewGroups.First().Key}");
        var colors = new HashSet<Color>();
        foreach (var theme in new[] { "daylight", "synthwave" })
        {
            Palette.Apply(w, theme);
            Settle(w);
            var ink = ((ISolidColorBrush)Arrow(more).Stroke!).Color;
            Assert.Equal(((ISolidColorBrush)w.FindResource("Muted")!).Color, ink);
            colors.Add(ink);
        }
        Assert.Equal(2, colors.Count);
    }

    [AvaloniaFact]
    public async Task AssistiveTechnologyCanExpandAndCollapseAGroup()
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        await ReviewAsync(f);
        var group = f.Model.OrganizerReview!.NewGroups.First();
        IExpandCollapseProvider Peer() => Assert.IsAssignableFrom<IExpandCollapseProvider>(
            ControlAutomationPeer.CreatePeerForElement(Tagged<Button>(w, $"expand:{group.Key}")));
        Peer().Collapse();
        Assert.False(group.Expanded);
        Peer().Expand();
        Settle(w);
        Assert.True(group.Expanded);
        Peer().Expand();
        Assert.True(group.Expanded);
        Peer().Collapse();
        Assert.False(group.Expanded);
    }

    private static Rect InWindow(Visual v, Visual w) => new Rect(v.Bounds.Size).TransformToAABB(v.TransformToVisual(w)!.Value);

    private static Border Part(Button b, string name) => b.GetVisualDescendants().OfType<Border>().Single(x => x.Name == name);

    private static ShapePath Arrow(Button b) => Assert.Single(b.GetVisualDescendants().OfType<ShapePath>());

    private static string[] Texts(Button b) => b.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text!).ToArray();

    private static bool Visible(IBrush? brush) => brush is ISolidColorBrush { Color.A: > 0 } s && s.Opacity > 0 || brush is not null and not ISolidColorBrush;

    private static double Opacity(Visual v, Visual top)
    {
        var o = 1.0;
        for (Visual? x = v; x != null; x = x.GetVisualParent())
        {
            o *= x.Opacity;
            if (ReferenceEquals(x, top)) break;
        }
        return o;
    }

    // Everything the button paints besides its arrow, its text and its keyboard underline.
    private static IEnumerable<string> Drawn(Button b)
    {
        foreach (var v in b.GetVisualDescendants().Prepend(b).OfType<Visual>())
        {
            if (v is Border { Name: "PART_Underline" } || !v.IsEffectivelyVisible || Opacity(v, b) <= 0) continue;
            var name = v is Control { Name: { } n } ? n : v.GetType().Name;
            if (v is Border border)
            {
                if (Visible(border.Background)) yield return $"{name} fill {border.Background}";
                if (Visible(border.BorderBrush) && border.BorderThickness != default) yield return $"{name} outline {border.BorderBrush} {border.BorderThickness}";
            }
            else if (v is Panel panel && panel.Background is ISolidColorBrush { Color.A: > 0 }) yield return $"{name} fill {panel.Background}";
        }
    }

    private static bool UnderlineShown(Button b)
    {
        var line = b.GetVisualDescendants().OfType<Border>().SingleOrDefault(x => x.Name == "PART_Underline");
        if (line is not { IsEffectivelyVisible: true } || Opacity(line, b) <= 0 || !Visible(line.Background) || line.Bounds.Height <= 0) return false;
        var label = b.GetVisualDescendants().OfType<TextBlock>().Single();
        var text = InWindow(label, b);
        var under = InWindow(line, b);
        // Beneath the label, spanning it, and no wider than the label: a line, not a box.
        return under.Top >= text.Bottom - 0.5 && under.Height <= 2.5 && under.Left <= text.Left + 0.5 &&
            under.Right >= text.Right - 0.5 && under.Width <= text.Width + 1;
    }

    private static bool RingShown(Button b) => Part(b, "PART_Ring").BorderBrush is ISolidColorBrush { Color.A: > 0 };

    // Nothing is drawn around the control at rest, but its hit area is generous.
    private static void AssertUnboxed(Button b)
    {
        Assert.DoesNotContain(b.Classes, c => c.StartsWith("action-"));
        Assert.False(b.IsPointerOver);
        Assert.Equal(0, Part(b, "PART_Tint").Opacity);
        if (!b.IsFocused) Assert.False(RingShown(b));
        Assert.True(b.Bounds.Width >= 32 && b.Bounds.Height >= 32, $"{b.Tag}: {b.Bounds}");
        Assert.NotNull(Arrow(b).Stroke);
    }

    // Nothing but an arrow and a label: no tint or ring parts, a generous hit area, keyboard-focusable.
    private static void AssertPlain(Button b)
    {
        Assert.DoesNotContain(b.Classes, c => c.StartsWith("action-"));
        Assert.DoesNotContain(b.GetVisualDescendants().OfType<Border>(), x => x.Name is "PART_Tint" or "PART_Ring");
        Assert.Empty(Drawn(b));
        Assert.True(b.Focusable && b.IsTabStop);
        Assert.True(b.Bounds.Width >= 32 && b.Bounds.Height >= 32, $"{b.Tag}: {b.Bounds}");
        Assert.NotNull(Arrow(b).Stroke);
        if (!b.IsFocused) Assert.False(UnderlineShown(b));
    }

    // Keyboard focus draws the underline, and no clipping ancestor cuts it.
    private static void AssertUnderlineVisible(Window w, Button b)
    {
        Assert.True(b.Focus(NavigationMethod.Tab));
        b.BringIntoView();
        Settle(w);
        Assert.True(UnderlineShown(b));
        Assert.Empty(Drawn(b));
        var line = InWindow(b.GetVisualDescendants().OfType<Border>().Single(x => x.Name == "PART_Underline"), w);
        foreach (var clip in b.GetVisualAncestors().Where(a => a.ClipToBounds).Prepend(b))
            Assert.True(InWindow(clip, w).Inflate(0.01).Contains(line), $"{b.Tag}: underline {line} is cut by {clip.GetType().Name} {InWindow(clip, w)}");
    }

    private static void AssertIcon(Button b, string name, string tip)
    {
        Assert.Empty(Texts(b));
        Assert.Equal(name, AutomationProperties.GetName(b));
        Assert.Equal(tip, ToolTip.GetTip(b));
    }

    private static void AssertDisclosure(Button b, string name, string tip, bool open)
    {
        Assert.Equal(name, AutomationProperties.GetName(b));
        Assert.Equal(tip, ToolTip.GetTip(b));
        var peer = Assert.IsAssignableFrom<IExpandCollapseProvider>(ControlAutomationPeer.CreatePeerForElement(b));
        Assert.Equal(open ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed, peer.ExpandCollapseState);
        var arrow = Arrow(b).Data!.Bounds; // right is taller than wide, down is wider than tall
        Assert.Equal(open, arrow.Width > arrow.Height);
    }

    // The whole ring lies within every ancestor that clips. The shared ring lost its left 3px here.
    private static void AssertRingVisible(Window w, Button b)
    {
        Assert.True(b.Focus(NavigationMethod.Tab));
        b.BringIntoView();
        Settle(w);
        Assert.True(RingShown(b));
        var ring = InWindow(Part(b, "PART_Ring"), w);
        foreach (var clip in b.GetVisualAncestors().Where(a => a.ClipToBounds).Prepend(b))
            Assert.True(InWindow(clip, w).Inflate(0.01).Contains(ring), $"{b.Tag}: ring {ring} is cut by {clip.GetType().Name} {InWindow(clip, w)}");
    }
}
