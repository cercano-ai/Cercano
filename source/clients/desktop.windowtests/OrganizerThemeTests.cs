using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Xunit;
using Shape = Avalonia.Controls.Shapes.Shape;

namespace Cercano.Desktop.WindowTests;

// Everything an organizer field, switch, menu or progress bar paints, in every state, comes from the theme.
public sealed partial class OrganizerEditingTests
{
    public static TheoryData<string> Themes => [.. Palette.Names];

    [AvaloniaTheory, MemberData(nameof(Themes))]
    public async Task FieldsSwitchesAndMenusPaintOnlyThemeColors(string theme)
    {
        await using var f = await Fixture.StartAsync();
        var w = f.Window;
        var off = new List<string>();
        void Check(Control c, string state) { Settle(c); off.AddRange(OffPalette(w, c, state)); }
        void Away() { w.MouseMove(new Point(1, 1)); Settle(w); }
        Palette.Apply(w, theme);
        OpenFromEntry(f);
        Press(w, Tagged<Button>(w, "scope-advanced"), PhysicalKey.Enter);
        foreach (var tag in new[] { "scope-existing", "scope-recaps" }) // on, off
        {
            var toggle = Tagged<ToggleSwitch>(w, tag);
            Away();
            Check(toggle, tag);
            Assert.True(toggle.Focus(NavigationMethod.Tab));
            toggle.BringIntoView();
            Check(toggle, tag + " focus");
            AssertFocusRing(w, toggle);
            var at = toggle.TranslatePoint(new Point(10, toggle.Bounds.Height / 2), w)!.Value;
            w.MouseMove(at);
            Check(toggle, tag + " hover");
            w.MouseDown(at, MouseButton.Left);
            Check(toggle, tag + " pressed");
            w.MouseUp(at, MouseButton.Left);
            Check(toggle, tag + " toggled");
            w.MouseDown(at, MouseButton.Left);
            w.MouseUp(at, MouseButton.Left);
            Settle(w);
        }
        Away();
        Click(w, Tagged<Button>(w, "organizer-analyze"));
        await WaitAsync(w, () => f.Model.OrganizerStep == OrganizerStep.Review);

        // The inline rename field: focused, focused under the pointer, hovered, at rest.
        var key = f.Model.OrganizerReview!.NewGroups.First().Key;
        Pick(w, $"more:{key}", "Rename…");
        var box = Tagged<TextBox>(w, $"name:{key}");
        await WaitAsync(w, () => box.IsFocused);
        Away();
        Check(box, "rename focus");
        AssertFieldFocus(w, box);
        w.MouseMove(box.TranslatePoint(new Point(10, 10), w)!.Value);
        Check(box, "rename focus and hover");
        AssertFieldFocus(w, box);
        Assert.True(Tagged<Button>(w, "organizer-continue").Focus(NavigationMethod.Tab));
        Check(box, "rename hover");
        Away();
        Check(box, "rename");

        // Menus, including a submenu and a highlighted item.
        var merge = Merge(OpenButtonMenu(w, $"more:{key}"));
        Check(Popup(Items(merge)[0]), "submenu");
        Check(Popup(merge), "group menu");
        ((ContextMenu)merge.Parent!).Close();
        var menu = OpenButtonMenu(w, "move:n1");
        Items(menu)[0].Focus(NavigationMethod.Tab);
        Check(Popup(menu), "chat menu");
        AssertFocusRing(w, Items(menu)[0]);
        menu.Close();
        Settle(w);

        // The Create new project dialog: focused field, then a problem shown.
        var dialog = await OpenCreateAsync(f, "n1");
        var name = InDialog<TextBox>(dialog, "create-name");
        Check(name, "create focus");
        AssertFieldFocus(w, name);
        name.Text = "Docs";
        Check((Control)dialog.Content!, "create problem");
        Assert.Equal(Theme(w, "Deep"), Assert.IsAssignableFrom<ISolidColorBrush>(dialog.Background).Color);
        CloseWith(dialog, PhysicalKey.Escape);
        Assert.True(off.Count == 0, string.Join(Environment.NewLine, off.Distinct()));
    }

    // The popup's own surface, with its focus rings but without the window behind it.
    private static Control Popup(Visual inside) => inside.GetVisualAncestors().OfType<OverlayPopupHost>().First();

    private static void AssertFocusRing(Window w, Control focused)
    {
        var ring = Assert.Single(AdornerLayer.GetAdornerLayer(focused)!.Children, c =>
            AdornerLayer.GetAdornedElement(c) is { } at && (at == focused || focused.IsVisualAncestorOf(at))); // a template can name a part to ring
        Assert.Equal(Theme(w, "Gold"), Assert.IsAssignableFrom<ISolidColorBrush>(Assert.IsType<Border>(ring).BorderBrush).Color);
    }

    private static Color Theme(Window w, string key) => Assert.IsAssignableFrom<ISolidColorBrush>(w.Resources[key]).Color;

    private static void AssertFieldFocus(Window w, TextBox box)
    {
        var border = box.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_BorderElement");
        Assert.Equal(Theme(w, "Gold"), Assert.IsAssignableFrom<ISolidColorBrush>(border.BorderBrush).Color);
        Assert.Equal(Theme(w, "Deep"), Assert.IsAssignableFrom<ISolidColorBrush>(border.Background).Color);
        Assert.NotEqual(default, border.BorderThickness);
    }

    // Each visible brush under the control whose color is not one of the window's theme resources.
    private static IEnumerable<string> OffPalette(Window w, Control root, string state)
    {
        var theme = w.Resources.Values.OfType<ISolidColorBrush>().Select(b => (b.Color.R, b.Color.G, b.Color.B)).ToHashSet();
        foreach (var v in root.GetVisualDescendants().Prepend(root))
        {
            if (!v.IsEffectivelyVisible || Opacity(v, root) <= 0) continue;
            (string, IBrush?)[] brushes = v switch
            {
                Border b => [("background", b.Background), ("border", b.BorderThickness == default ? null : b.BorderBrush)],
                Panel p => [("background", p.Background)],
                ContentPresenter c => [("background", c.Background), ("border", c.BorderThickness == default ? null : c.BorderBrush)],
                Shape s => [("fill", s.Fill), ("stroke", s.StrokeThickness > 0 ? s.Stroke : null)],
                TextPresenter t => [("text", string.IsNullOrEmpty(t.Text) ? null : t.GetValue(TextElement.ForegroundProperty)), ("caret", t.CaretBrush), ("selection", t.SelectionBrush), ("selected text", t.SelectionForegroundBrush)],
                TextBlock t => [("text", string.IsNullOrEmpty(t.Text) ? null : t.Foreground)],
                _ => [],
            };
            foreach (var (part, brush) in brushes)
                if (Visible(brush) && !(brush is ISolidColorBrush s && theme.Contains((s.Color.R, s.Color.G, s.Color.B))))
                    yield return $"{state}: {v.GetType().Name}#{(v as Control)?.Name} {part} {brush}";
        }
    }
}
