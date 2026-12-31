using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.Utilities;

namespace Cercano.Desktop;

public sealed partial class ChatEditor
{
    /// <summary>The prompt's text presenter, which draws attached image markers in the theme accent.</summary>
    private sealed class DraftPresenter : TextPresenter
    {
        private static readonly StyledProperty<IBrush?> MarkerBrushProperty =
            AvaloniaProperty.Register<DraftPresenter, IBrush?>("MarkerBrush");

        private DraftPresenter() => Bind(MarkerBrushProperty, new DynamicResourceExtension("Cyan"));

        internal void RefreshMarkers() => InvalidateTextLayout();

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == MarkerBrushProperty) InvalidateTextLayout();
        }

        protected override TextLayout CreateTextLayout()
        {
            var plain = base.CreateTextLayout();
            if (GetValue(MarkerBrushProperty) is not { } accent || TemplatedParent is not DraftBox box) return plain;
            var markers = WorkspaceViewModel.ImageMarkers(Text, box.Images).ToArray();
            if (markers.Length == 0) return plain;

            var text = Text!;
            var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch, FontVariations);
            GenericTextRunProperties Style(IBrush? brush, TextDecorationCollection? decorations = null) =>
                new(typeface, FontSize, decorations, brush, fontFeatures: FontFeatures);

            // The override the base presenter would apply: composing text or the selection.
            var (from, to) = (Math.Min(SelectionStart, SelectionEnd), Math.Max(SelectionStart, SelectionEnd));
            var preedit = PreeditText ?? "";
            GenericTextRunProperties? over = null;
            if (preedit.Length != 0)
            {
                from = to = Math.Clamp(CaretIndex, 0, text.Length);
                text = text.Insert(from, preedit);
                over = Style(Foreground, TextDecorations.Underline);
            }
            else if (ShowSelectionHighlight && from != to && SelectionForegroundBrush is { } selected) over = Style(selected);
            else from = to = 0;

            // Cut that range out of the markers; text after composing text moves right.
            var marked = Style(accent);
            List<ValueSpan<TextRunProperties>> spans = [];
            void Add(int start, int end, TextRunProperties style)
            {
                if (end > start) spans.Add(new(start, end - start, style));
            }
            foreach (var (start, length, _) in markers)
            {
                var end = start + length;
                if (over is null) Add(start, end, marked);
                else
                {
                    Add(start, Math.Min(end, from), marked);
                    Add(Math.Max(start, to) + preedit.Length, end + preedit.Length, marked);
                }
            }
            if (over is not null) Add(from, to + preedit.Length, over);
            spans.Sort((a, b) => a.Start.CompareTo(b.Start));

            using (plain)
                return new TextLayout(text, typeface, FontSize, Foreground, TextAlignment, TextWrapping, null, null,
                    FlowDirection, plain.MaxWidth, plain.MaxHeight, LineHeight, LetterSpacing, 0, FontFeatures, spans);
        }

        // Fluent's TextBox template with this presenter, without the parts the prompt never uses
        // (inner content, floating placeholder, validation). A template is the only way to supply one.
        internal static readonly IControlTemplate BoxTemplate = new FuncControlTemplate<DraftBox>((_, scope) =>
        {
            var border = new Border
            {
                Name = "PART_BorderElement",
                [!Border.BackgroundProperty] = new TemplateBinding(BackgroundProperty),
                [!Border.BorderBrushProperty] = new TemplateBinding(TemplatedControl.BorderBrushProperty),
                [!Border.BorderThicknessProperty] = new TemplateBinding(TemplatedControl.BorderThicknessProperty),
                [!Border.CornerRadiusProperty] = new TemplateBinding(TemplatedControl.CornerRadiusProperty),
                [!MinWidthProperty] = new TemplateBinding(MinWidthProperty),
                [!MinHeightProperty] = new TemplateBinding(MinHeightProperty),
            }.RegisterInNameScope(scope);
            var presenter = new DraftPresenter
            {
                Name = "PART_TextPresenter",
                [!TextProperty] = new TemplateBinding(TextBox.TextProperty) { Mode = BindingMode.TwoWay },
                [!CaretBlinkIntervalProperty] = new TemplateBinding(TextBox.CaretBlinkIntervalProperty),
                [!CaretIndexProperty] = new TemplateBinding(TextBox.CaretIndexProperty),
                [!SelectionStartProperty] = new TemplateBinding(TextBox.SelectionStartProperty),
                [!SelectionEndProperty] = new TemplateBinding(TextBox.SelectionEndProperty),
                [!TextAlignmentProperty] = new TemplateBinding(TextBox.TextAlignmentProperty),
                [!TextWrappingProperty] = new TemplateBinding(TextBox.TextWrappingProperty),
                [!LineHeightProperty] = new TemplateBinding(TextBox.LineHeightProperty),
                [!LetterSpacingProperty] = new TemplateBinding(TextBox.LetterSpacingProperty),
                [!SelectionBrushProperty] = new TemplateBinding(TextBox.SelectionBrushProperty),
                [!SelectionForegroundBrushProperty] = new TemplateBinding(TextBox.SelectionForegroundBrushProperty),
                [!CaretBrushProperty] = new TemplateBinding(TextBox.CaretBrushProperty),
                [!HorizontalAlignmentProperty] = new TemplateBinding(TextBox.HorizontalContentAlignmentProperty),
                [!VerticalAlignmentProperty] = new TemplateBinding(TextBox.VerticalContentAlignmentProperty),
            }.RegisterInNameScope(scope);
            var placeholder = new TextBlock
            {
                Name = "PART_Placeholder",
                [!TextBlock.ForegroundProperty] = new TemplateBinding(TextBox.PlaceholderForegroundProperty),
                [!OpacityProperty] = new DynamicResourceExtension("TextControlPlaceholderOpacity"),
                [!TextBlock.TextProperty] = new TemplateBinding(TextBox.PlaceholderTextProperty),
                [!TextBlock.TextAlignmentProperty] = new TemplateBinding(TextBox.TextAlignmentProperty),
                [!TextBlock.TextWrappingProperty] = new TemplateBinding(TextBox.TextWrappingProperty),
                [!HorizontalAlignmentProperty] = new TemplateBinding(TextBox.HorizontalContentAlignmentProperty),
                [!VerticalAlignmentProperty] = new TemplateBinding(TextBox.VerticalContentAlignmentProperty),
                [!IsVisibleProperty] = new MultiBinding
                {
                    Converter = BoolConverters.And,
                    Bindings =
                    [
                        presenter.GetObservable(PreeditTextProperty, string.IsNullOrEmpty).ToBinding(),
                        presenter.GetObservable(TextProperty, string.IsNullOrEmpty).ToBinding(),
                    ],
                },
            }.RegisterInNameScope(scope);
            var scroller = new ScrollViewer
            {
                Name = "PART_ScrollViewer",
                [!ScrollViewer.HorizontalScrollBarVisibilityProperty] = new TemplateBinding(ScrollViewer.HorizontalScrollBarVisibilityProperty),
                [!ScrollViewer.VerticalScrollBarVisibilityProperty] = new TemplateBinding(ScrollViewer.VerticalScrollBarVisibilityProperty),
                [!ScrollViewer.IsScrollChainingEnabledProperty] = new TemplateBinding(ScrollViewer.IsScrollChainingEnabledProperty),
                [!ScrollViewer.AllowAutoHideProperty] = new TemplateBinding(ScrollViewer.AllowAutoHideProperty),
                [!ScrollViewer.BringIntoViewOnFocusChangeProperty] = new TemplateBinding(ScrollViewer.BringIntoViewOnFocusChangeProperty),
                [!MarginProperty] = new TemplateBinding(TemplatedControl.PaddingProperty),
                Content = new Panel { Children = { placeholder, presenter } },
                Styles =
                {
                    new Style(x => x.OfType<ScrollContentPresenter>().Name("PART_ContentPresenter"))
                    {
                        Setters = { new Setter(CursorProperty, new Cursor(StandardCursorType.Ibeam)) },
                    },
                },
            }.RegisterInNameScope(scope);
            return new Panel
            {
                Children =
                {
                    border,
                    new Border { [!MarginProperty] = new TemplateBinding(TemplatedControl.BorderThicknessProperty), Child = scroller },
                },
            };
        });
    }
}
