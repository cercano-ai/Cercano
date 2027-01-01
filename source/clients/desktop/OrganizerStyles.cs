using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Styling;

namespace Cercano.Desktop;

/// <summary>
/// Theme colors for the stock controls in the organizer, its menus and its dialog. Fluent paints their
/// focus, hover and checked states directly on template parts, so local colors alone do not reach them.
/// </summary>
internal static class OrganizerStyles
{
    private static readonly string[] Interactive = ["", ":pointerover", ":pressed"];

    internal static void AddFields(Styles styles)
    {
        void Box(string state, string border)
        {
            styles.Add(Style(x => Is<TextBox>(x, state).Template().OfType<Border>().Name("PART_BorderElement"),
                (Border.BackgroundProperty, "Deep"), (Border.BorderBrushProperty, border)));
            styles.Add(Style(x => Is<TextBox>(x, state), (TextBox.ForegroundProperty, "Body")));
        }
        Box(":pointerover", "Muted");
        Box(":focus", "Gold"); // after hover: a focused field keeps its focus border under the pointer
    }

    internal static void AddSwitches(Styles styles)
    {
        foreach (var state in Interactive)
        {
            // Off: an outline and a knob. On: filled like the Settings sliders, with a background-colored knob.
            var ink = state.Length == 0 ? "Muted" : "Strong";
            styles.Add(Style(x => Is<ToggleSwitch>(x, state).Template().OfType<Border>().Name("OuterBorder"),
                (Border.BackgroundProperty, "Deep"), (Border.BorderBrushProperty, ink)));
            styles.Add(Style(x => Is<ToggleSwitch>(x, state).Template().OfType<Ellipse>().Name("SwitchKnobOff"), (Shape.FillProperty, ink)));
            styles.Add(Style(x => Is<ToggleSwitch>(x, state).Template().OfType<Border>().Name("SwitchKnobBounds"),
                (Border.BackgroundProperty, "Lime"), (Border.BorderBrushProperty, state.Length == 0 ? "Lime" : "Strong")));
            styles.Add(Style(x => Is<ToggleSwitch>(x, state).Template().OfType<Ellipse>().Name("SwitchKnobOn"), (Shape.FillProperty, "Deep")));
        }
        styles.Add(FocusRing<ToggleSwitch>());
    }

    internal static void Theme(ContextMenu menu)
    {
        menu.Bind(ContextMenu.BackgroundProperty, new DynamicResourceExtension("Surface"));
        menu.Bind(ContextMenu.BorderBrushProperty, new DynamicResourceExtension("Line"));
        menu.Styles.Add(FocusRing<MenuItem>());
        // Every border in an item's template: its own row, and the frame of its submenu.
        menu.Styles.Add(Style(x => Is<MenuItem>(x, "").Template().OfType<Border>(),
            (Border.BackgroundProperty, "Surface"), (Border.BorderBrushProperty, "Line")));
        foreach (var state in new[] { "", ":selected", ":pressed", ":open" })
        {
            menu.Styles.Add(Style(x => Is<MenuItem>(x, state).Template().OfType<ContentPresenter>().Name("PART_HeaderPresenter"),
                (ContentPresenter.ForegroundProperty, "Body")));
            menu.Styles.Add(Style(x => Is<MenuItem>(x, state).Template().OfType<Avalonia.Controls.Shapes.Path>(), (Shape.FillProperty, "Body")));
            if (state.Length != 0)
                menu.Styles.Add(Style(x => Is<MenuItem>(x, state).Template().OfType<Border>().Name("PART_LayoutRoot"), (Border.BackgroundProperty, "Line")));
        }
    }

    // The stock focus ring is black and white; this one matches the organizer's buttons.
    private static Style FocusRing<T>() where T : Control => new(x => x.OfType<T>())
    {
        Setters =
        {
            new Setter(Control.FocusAdornerProperty, new FuncTemplate<Control>(() =>
            {
                var ring = new Border { BorderThickness = new(2), CornerRadius = new(5), IsHitTestVisible = false };
                ring.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Gold"));
                return ring;
            })),
        },
    };

    // Values set inside a stock template outrank a plain style but not a conditional one, so the resting
    // state needs a condition too: "enabled".
    private static Selector Is<T>(Selector? x, string state) where T : StyledElement =>
        state.Length == 0 ? x.OfType<T>().Not(y => y.Class(":disabled")) : x.OfType<T>().Class(state);

    private static Style Style(Func<Selector?, Selector> selector, params (AvaloniaProperty Property, string Resource)[] colors)
    {
        var style = new Style(selector);
        foreach (var (property, resource) in colors) style.Setters.Add(new Setter(property, new DynamicResourceExtension(resource)));
        return style;
    }
}
