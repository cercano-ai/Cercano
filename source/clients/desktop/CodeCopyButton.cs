using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using ShapePath = Avalonia.Controls.Shapes.Path;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Cercano.Desktop;

internal sealed class CodeCopyButton : Button
{
    private static readonly Geometry Pages = Geometry.Parse("M 9,11 L 3,11 L 3,2 L 10,2 L 10,5 M 6,5 L 13,5 L 13,14 L 6,14 Z");
    private static readonly Geometry Check = Geometry.Parse("M 3,8 L 6.5,11.5 L 13,4.5");
    private static readonly FuncControlTemplate<Button> BareButton = new((_, _) => new Border
    {
        Background = Brushes.Transparent,
        Child = new ContentPresenter
        {
            [!ContentPresenter.ContentProperty] = new TemplateBinding(ContentProperty),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        }
    });

    private readonly string code;
    private readonly ShapePath pages = Icon(Pages, "InlineCode");
    private readonly ShapePath check = Icon(Check, "Success");
    private readonly DispatcherTimer feedback = new() { Interval = TimeSpan.FromSeconds(1.2) };
    private bool writing;

    protected override Type StyleKeyOverride => typeof(Button);

    internal CodeCopyButton(string code)
    {
        this.code = code;
        Width = Height = 22;
        MinWidth = MinHeight = 0;
        Template = BareButton;
        Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
        AutomationProperties.SetName(this, "Copy code");
        ToolTip.SetTip(this, "Copy code");
        feedback.Tick += (_, _) => ResetFeedback();
        ResetFeedback();
    }

    protected override void OnGettingFocus(FocusChangingEventArgs e)
    {
        base.OnGettingFocus(e);
        // Moving focus on a pointer press would clear SelectableTextBlock's selection.
        if (e.NavigationMethod == NavigationMethod.Pointer) e.TryCancel();
    }

    protected override async void OnClick()
    {
        base.OnClick();
        if (writing || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;

        ResetFeedback();
        writing = true;
        try
        {
            await clipboard.SetTextAsync(code);
        }
        catch (Exception)
        {
            // An unavailable clipboard must not crash the UI or show success.
            return;
        }
        finally { writing = false; }

        if (!this.IsAttachedToVisualTree()) return;
        Content = check;
        feedback.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ResetFeedback();
        base.OnDetachedFromVisualTree(e);
    }

    private void ResetFeedback()
    {
        feedback.Stop();
        Content = pages;
    }

    private static ShapePath Icon(Geometry geometry, string resource) => new()
    {
        Data = geometry, Width = 16, Height = 16, IsHitTestVisible = false,
        StrokeThickness = 1.25, StrokeJoin = PenLineJoin.Round,
        [!Avalonia.Controls.Shapes.Shape.StrokeProperty] = new DynamicResourceExtension(resource)
    };
}
