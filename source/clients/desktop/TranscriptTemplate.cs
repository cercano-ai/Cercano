using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Documents;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Cercano.Desktop;

internal sealed class TranscriptTemplate : Border
{
    // Conversational user/assistant prose uses the shared ChatTypography definition.
    private readonly bool chatProse;

    private readonly SelectableTextBlock body = new()
    {
        FontSize = 16, LineHeight = 25, TextWrapping = TextWrapping.Wrap,
        // Empty areas of a line must still be hit-testable so plain clicks collapse the
        // selection, double-clicks find the nearest word and drags can start there.
        Background = Brushes.Transparent
    };
    private readonly StackPanel? markdown; // assistant rows render styled Markdown blocks
    private ToggleButton? detailToggle;
    private TextBlock? toolStatus; // muted running / failed / duration note on tool lines
    private Control? headingLabel;
    private readonly string ink = "Body";
    private readonly double proseSize = 16, proseLine = 25;
    private TranscriptSelection? selection;

    public long Measures { get; private set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        Measures++;
        return base.MeasureOverride(availableSize);
    }

    public void Update(TranscriptRow row)
    {
        // Rebuilt content invalidates tracked offsets; never highlight or copy stale ranges.
        selection?.Reset(this);
        bool expandedTool = row.Kind == TranscriptKind.Tool && row.Expanded && row.HasDetail;
        if (markdown is not { } panel)
        {
            if (row.Kind == TranscriptKind.User) SetPromptText(body, row.Text, ink);
            else body.Text = row.Text;
        }
        else if (row.Kind == TranscriptKind.Assistant)
        {
            CrashReport.Mark(CrashStage.Rendering);
            var parsed = MarkdownText.Parse(row.Text);
            var used = new HashSet<string>(StringComparer.Ordinal);
            BuildMarkdown(panel, parsed, new(chatProse, row), size: proseSize, lineHeight: proseLine, after: (block, control) => ReplyImageLinks(row, block, control, panel, used));
            ReleaseThumbnails(used);
        }
        else if (expandedTool)
        {
            CrashReport.Mark(CrashStage.Rendering);
            panel.Children.Clear();
            panel.Children.Add(CodeBlock(new MarkdownCodeBlock("", row.Text), ToolDetailText.Format(row)));
            // Images the call returned: only inside its expanded detail, never under YOU.
            if (row.ToolImages is { Count: > 0 } images) ToolImageButtons(row, images, panel);
        }
        else if (TranscriptDisplay.Blocks(row) is { } blocks)
        {
            CrashReport.Mark(CrashStage.Rendering);
            // Info callouts and paused-run alerts (ask_user questions) get the same safe transcript link
            // routing as replies; tool rows stay display-only.
            BuildMarkdown(panel, blocks, row.Kind is TranscriptKind.Info or TranscriptKind.Error ? new(LinkRow: row) : default,
                ink, proseSize, proseLine);
        }
        else
        {
            // Collapsed tool rows keep their literal monospace body inside the panel.
            panel.Children.Clear();
            body.Text = row.Text;
            panel.Children.Add(body);
        }
        // Tool lines show a compact action description, never the raw payload.
        if (row.Kind == TranscriptKind.Tool && body.Parent != null && !expandedTool)
            body.Text = TranscriptPresentation.Describe(row, grouped);
        if (toolStatus != null)
        {
            var status = TranscriptPresentation.Status(row);
            toolStatus.Text = status;
            toolStatus.IsVisible = status.Length != 0;
            toolStatus.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(status.Contains("failed") ? "Error" : "Muted"));
        }
        if (detailToggle != null)
        {
            detailToggle.Content = row.Expanded ? "▾" : "▸";
            detailToggle.IsChecked = row.Expanded;
        }
        // The virtualizer needs the new height in this measure pass, before
        // Avalonia's deferred child layout queue has propagated up the tree.
        Child?.InvalidateMeasure();
        InvalidateMeasure();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        selection = TranscriptSelection.For((Control?)this.FindAncestorOfType<TranscriptControl>() ?? this);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        selection?.Reset(this);
        selection = null;
        base.OnDetachedFromVisualTree(e);
    }

    public TranscriptTemplate(TranscriptRow row, bool mainChat = false)
    {
        // Main chat, sub-agent Progress and Saved messages all render through here.
        chatProse = row.Kind is TranscriptKind.User or TranscriptKind.Assistant;
        if (chatProse)
        {
            (proseSize, proseLine) = (ChatTypography.Size, ChatTypography.LineHeight);
            ChatTypography.Apply(body);
        }
        Margin = new(24, 9);
        MinHeight = 25;
        var (heading, accent) = row.Kind switch
        {
            TranscriptKind.User => ("▶ YOU", "Lime"),
            TranscriptKind.Assistant => ("▒▒  CERCANO", "Orange"),
            TranscriptKind.Tool => (null, "Lime"), // inline actions: no TOOL label
            TranscriptKind.Warning => ("⚠  Warning", "Warning"),
            TranscriptKind.Error => (row.Heading ?? "⚠  Error", "Error"),
            TranscriptKind.Info => ("ⓘ  Info", "Cyan"),
            TranscriptKind.Attachment => ("Attachment", "Attachment"),
            TranscriptKind.Recap => ("recap", "Lime"),
            _ => (null, "Body")
        };
        ink = row.Kind switch
        {
            TranscriptKind.User => "Strong",
            TranscriptKind.Info => "Muted",
            TranscriptKind.Recap => "Gold",
            TranscriptKind.Attachment => "Attachment",
            _ => "Body"
        };
        body.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(ink));
        if (row.Kind is TranscriptKind.Warning or TranscriptKind.Error or TranscriptKind.Info)
            (proseSize, proseLine) = (15, 21);
        // Assistant, Info and tool rows render Markdown blocks; Info/tool blocks are a
        // display-only projection (TranscriptDisplay) and never rewrite row.Text.
        if (row.Kind == TranscriptKind.Assistant || TranscriptDisplay.UsesBlocks(row))
            markdown = new StackPanel { Spacing = 8 };
        Update(row);
        if (row.Kind is TranscriptKind.User or TranscriptKind.Code)
        {
            // The study's message boxes are square (Box() has no corner radius).
            Bind(BackgroundProperty, new DynamicResourceExtension(row.Kind == TranscriptKind.User ? "Navy" : "Surface"));
            Padding = new(14);
        }
        if (row.Kind is TranscriptKind.Warning or TranscriptKind.Error or TranscriptKind.Info)
        {
            Bind(BorderBrushProperty, new DynamicResourceExtension(accent));
            BorderThickness = new(3, 0, 0, 0);
            Padding = new(13, 2, 0, 2);
            body.FontSize = 15;
            body.LineHeight = 21;
        }
        if (row.Kind == TranscriptKind.Tool && row.Blocks == null)
        {
            BuildToolLine(row, accent);
            return;
        }
        if (row.Kind == TranscriptKind.Code)
            body.FontFamily = "Menlo, Consolas, monospace";
        if (row.Kind == TranscriptKind.Recap) body.FontStyle = FontStyle.Italic;
        if (heading != null || markdown != null)
        {
            Control content = markdown is { } md ? md : body;
            StackPanel stack;
            if (heading == null) Child = content;
            else
            {
                var label = new TextBlock
                {
                    Text = heading, FontFamily = "Menlo, Consolas, monospace",
                    FontSize = row.Kind switch
                    {
                        TranscriptKind.User => 12,
                        TranscriptKind.Assistant => 15,
                        _ => 14
                    },
                    FontWeight = row.Kind is TranscriptKind.Warning or TranscriptKind.Error or TranscriptKind.Info
                        ? FontWeight.SemiBold
                        : FontWeight.Normal
                };
                label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(accent));
                headingLabel = row.Kind == TranscriptKind.Assistant ? AssistantHeader(label) : label;
                stack = new StackPanel
                {
                    Spacing = row.Kind switch
                    {
                        TranscriptKind.User => 8,
                        TranscriptKind.Assistant => 6,
                        _ => 4
                    },
                    Children = { headingLabel }
                };
                Child = stack;
                // Rows with saved blocks render the blocks instead of the flat body.
                if (markdown != null || row.Blocks == null) stack.Children.Add(content);
            }
            if (markdown != null)
            {
                // Saved assistant replies can carry image blocks: thumbnails under the text.
                if (row.Kind == TranscriptKind.Assistant && row.Blocks is { } replyBlocks && Child is StackPanel replyHost)
                    ReplyImageButtons(row, replyBlocks, replyHost);
                return;
            }
        }
        else Child = body;
        if (row.Blocks is not { } blocks) return;
        if (markdown != null) return;
        // Non-assistant rows with saved blocks render them directly under the body.
        var host = Child as StackPanel;
        if (host == null)
        {
            host = new StackPanel();
            if (Child is Control existing) host.Children.Add(existing);
            Child = host;
        }
        for (int i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (block.Data == null)
            {
                var text = new SelectableTextBlock
                {
                    FontSize = 16, LineHeight = 25, TextWrapping = TextWrapping.Wrap, Background = Brushes.Transparent
                };
                text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(ink));
                if (row.Kind == TranscriptKind.User && !SavedBlocks.IsImagePlaceholder(block))
                {
                    ChatTypography.Apply(text);
                    SetPromptText(text, block.Text, ink);
                }
                else text.Text = block.Text;
                host.Children.Add(text);
                if (SavedBlocks.NeedsReplacement(block))
                {
                    var replace = new Button { Content = "Attach replacement to draft…" }.As(ActionKind.Secondary);
                    replace.Click += (_, args) =>
                    {
                        if (TopLevel.GetTopLevel(replace) is MainWindow { DataContext: WorkspaceViewModel { ShowComposer: true } } window)
                            window.ChooseImages(replace, args);
                    };
                    host.Children.Add(replace);
                }
                continue;
            }
            var index = i;
            var button = new Button { Content = new ImageSurface { Thumbnail = true, Block = block, Width = 156, Height = 104, IsHitTestVisible = false } };
            Avalonia.Automation.AutomationProperties.SetName(button, "Preview attached image");
            button.Click += (_, _) => row.OpenImage(index);
            host.Children.Add(button);
        }
    }

    // Reply images: an inline bounded thumbnail per local image reference
    // (![alt](path)), placed right after the Markdown block that references it, in
    // reply order. Clicks go to the window's workspace, which opens the image in
    // the existing preview pane without touching the transcript scroll.
    // Thumbnails survive streaming rebuilds (keyed by reference) so they do not
    // re-read or re-decode on every token.
    private readonly Dictionary<string, ReplyThumbnail> thumbnails = new(StringComparer.Ordinal);

    private void ReplyImageLinks(TranscriptRow row, MarkdownBlock block, Control? prose, StackPanel panel, HashSet<string> used)
    {
        // A paragraph holding only images is replaced by their embeds, whose captions and
        // accessible names carry the alt text; prose around an image keeps it inline.
        var standalone = block is MarkdownParagraph { Runs: var only } &&
                         only.All(r => r.Image || string.IsNullOrWhiteSpace(r.Text)) && only.Any(r => r.Image);
        var embedded = 0;
        var runs = block switch
        {
            MarkdownParagraph p => p.Runs, MarkdownHeading h => h.Runs, MarkdownQuote q => q.Runs,
            MarkdownItem it => it.Runs,
            MarkdownTable t => t.Header.SelectMany(c => c).Concat(t.Rows.SelectMany(r => r.SelectMany(c => c))),
            _ => []
        };
        WrapPanel? strip = null;
        foreach (var run in runs)
        {
            if (used.Count >= 16) break; // Bound work and retained thumbnails per transcript row.
            if (run is not { Image: true, Url: { } reference } || !used.Add(reference)) continue;
            if (!thumbnails.TryGetValue(reference, out var thumb) || thumb.Alt != run.Text)
            {
                thumb?.Release();
                thumbnails[reference] = thumb = new ReplyThumbnail(row, reference, run.Text);
            }
            (thumb.Parent as Panel)?.Children.Remove(thumb);
            strip ??= new WrapPanel { Name = "ReplyImages" };
            strip.Children.Add(thumb);
            embedded++;
        }
        if (strip != null) panel.Children.Add(strip);
        // Only when every image got its own embed here; otherwise the text is the only place it shows.
        if (standalone && prose != null && embedded == block switch { MarkdownParagraph p => p.Runs.Count(r => r.Image), _ => -1 })
            panel.Children.Remove(prose);
    }

    private void ReleaseThumbnails(HashSet<string> used)
    {
        foreach (var reference in thumbnails.Keys.Where(r => !used.Contains(r)).ToList())
        {
            thumbnails[reference].Release();
            thumbnails.Remove(reference);
        }
    }

    // Saved reply image blocks as thumbnails; same click route as user attachments.
    private static void ReplyImageButtons(TranscriptRow row, IReadOnlyList<SavedBlock> blocks, StackPanel host)
    {
        for (int i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (block.Data == null)
            {
                // Projection keeps only image placeholders here (text is in the Markdown body).
                var note = new SelectableTextBlock { Text = block.Text, TextWrapping = TextWrapping.Wrap, Background = Brushes.Transparent };
                note.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Muted"));
                host.Children.Add(note);
                continue;
            }
            var index = i;
            var button = new Button { Content = new ImageSurface { Thumbnail = true, Block = block, Width = 156, Height = 104, IsHitTestVisible = false } };
            Avalonia.Automation.AutomationProperties.SetName(button, "Preview reply image");
            button.Click += (_, _) => row.OpenImage(index);
            host.Children.Add(button);
        }
    }

    // Saved tool-result images as thumbnails in an expanded tool call; same preview route.
    private static void ToolImageButtons(TranscriptRow row, IReadOnlyList<SavedBlock> blocks, StackPanel host)
    {
        var strip = new WrapPanel { Name = "ToolImages" };
        for (int i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (block.Data == null)
            {
                var note = new SelectableTextBlock { Text = block.Text, TextWrapping = TextWrapping.Wrap, Background = Brushes.Transparent };
                note.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Muted"));
                strip.Children.Add(note);
                continue;
            }
            var index = i;
            var button = new Button { Content = new ImageSurface { Thumbnail = true, Block = block, Width = 156, Height = 104, IsHitTestVisible = false } };
            Avalonia.Automation.AutomationProperties.SetName(button, "Preview tool image");
            button.Click += (_, _) => row.OpenToolImage(index);
            strip.Children.Add(button);
        }
        host.Children.Add(strip);
    }

    internal const double GroupIndent = 12;
    private bool grouped;

    // Inner rows of an expanded tool group sit one indent right of the summary caret.
    // Horizontal only: the vertical margin is left as the row kind set it.
    internal void SetGroupIndent(TranscriptRow row, bool indent)
    {
        if (indent == grouped) return;
        grouped = indent;
        var delta = indent ? GroupIndent : -GroupIndent;
        Margin = new(Margin.Left + delta, Margin.Top, Margin.Right, Margin.Bottom);
        if (row.Activity != null) Update(row); // a member's line differs from a call on its own
    }

    // The assistant header pairs an orange ▒▒ checkerboard logo with the CERCANO wordmark.
    // In one line the shade glyphs fill the whole font cell (ascent..descent) while the
    // capitals stand on the baseline, so the logo's ink center sits below the wordmark's.
    // Split it into logo + wordmark and nudge the logo (render-only, no layout change) so
    // both ink centers coincide. Font, size, color, spacing and the single header are kept.
    private static Control AssistantHeader(TextBlock template)
    {
        TextBlock Part(string text)
        {
            var part = new TextBlock
            {
                Text = text, FontFamily = template.FontFamily, FontSize = template.FontSize,
                FontWeight = template.FontWeight, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top
            };
            part.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Orange"));
            return part;
        }
        var logo = Part("▒▒");
        var word = Part("  CERCANO"); // keeps the original two-cell gap
        logo.RenderTransform = new TranslateTransform(0, LogoOffset(template));
        // A Grid (not a StackPanel) so the row's only StackPanel child stays the Markdown panel.
        Grid.SetColumn(word, 1);
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto"),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            Classes = { "assistant-header" },
            Children = { logo, word }
        };
        Avalonia.Automation.AutomationProperties.SetName(header, "CERCANO");
        return header;
    }

    // Vertical shift (DIPs, whole pixels to keep the checkerboard crisp) that moves the
    // logo's outline ink center onto the wordmark's.
    internal static double LogoOffset(TextBlock template)
    {
        var typeface = new Typeface(template.FontFamily, template.FontStyle, template.FontWeight);
        double Center(string text)
        {
            var formatted = new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, typeface, template.FontSize, Brushes.Black);
            var bounds = formatted.BuildGeometry(new Point())?.Bounds ?? default;
            return bounds.Height > 0 ? bounds.Center.Y : double.NaN;
        }
        var delta = Center("CERCANO") - Center("▒▒");
        return double.IsFinite(delta) ? Math.Round(delta) : 0;
    }

    private bool continuation;

    // An assistant row continuing a turn (after tool calls) drops its repeated CERCANO header.
    internal void SetContinuation(bool value)
    {
        if (value == continuation || headingLabel == null) return;
        continuation = value;
        headingLabel.IsVisible = !value;
        if (value) Margin = new(Margin.Left, 2, Margin.Right, Margin.Bottom);
        else Margin = new(Margin.Left, 9, Margin.Right, Margin.Bottom);
    }

    internal bool IsContinuation => continuation;

    // Bare glyph caret: the Fluent template paints hover, pressed and checked backgrounds,
    // so re-template to a transparent hit area around the presenter. Still a focusable button.
    private static readonly Avalonia.Controls.Templates.FuncControlTemplate<ToggleButton> BareCaret = new((_, _) =>
        new Border
        {
            Background = Brushes.Transparent,
            Child = new Avalonia.Controls.Presenters.ContentPresenter
            {
                // Not PART_ContentPresenter: Fluent's hover/checked styles target that name.
                Name = "CaretPresenter",
                [!Avalonia.Controls.Presenters.ContentPresenter.ContentProperty] = new Avalonia.Data.TemplateBinding(ContentControl.ContentProperty),
                [!Avalonia.Controls.Presenters.ContentPresenter.PaddingProperty] = new Avalonia.Data.TemplateBinding(PaddingProperty),
                [!Avalonia.Controls.Presenters.ContentPresenter.VerticalContentAlignmentProperty] =
                    new Avalonia.Data.TemplateBinding(ContentControl.VerticalContentAlignmentProperty),
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center
            }
        });

    private void BuildToolLine(TranscriptRow row, string accent)
    {
        Margin = new(24, 2);
        body.FontFamily = "Menlo, Consolas, monospace";
        body.FontSize = 14;
        body.TextWrapping = TextWrapping.NoWrap;
        body.TextTrimming = TextTrimming.CharacterEllipsis;
        body.MaxLines = 1;
        body.Text = TranscriptPresentation.Describe(row);
        var line = new DockPanel();
        if (row.IsToolGroup || row.ToolUseId != null)
        {
            detailToggle = new ToggleButton
            {
                Content = row.Expanded ? "▾" : "▸",
                FontFamily = new FontFamily("Menlo, Consolas, monospace"),
                FontSize = 12,
                Padding = new(6, 0),
                MinWidth = 0,
                Background = Brushes.Transparent,
                BorderThickness = new(0),
                Focusable = true,
                Template = BareCaret,
                // Pin the caret to the first 25px line; centring it in the row
                // would drift it into the middle of expanded multiline detail.
                Height = 25,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            detailToggle.Bind(ToggleButton.ForegroundProperty, new DynamicResourceExtension(accent));
            Avalonia.Automation.AutomationProperties.SetName(detailToggle, row.IsToolGroup ? "Toggle tool group" : "Toggle tool detail");
            detailToggle.IsChecked = row.Expanded;
            detailToggle.Click += (_, _) =>
            {
                var expand = !row.Expanded;
                if (row.ToggleDetail is { } toggle) toggle(row, expand);
                else if (TopLevel.GetTopLevel(detailToggle) is MainWindow { DataContext: WorkspaceViewModel vm })
                    {
                        if (row.IsToolGroup) vm.ToggleToolGroup(row);
                        else vm.RequestToolDetail(row, expand);
                    }
            };
            DockPanel.SetDock(detailToggle, Dock.Left);
            line.Children.Add(detailToggle);
        }
        else
        {
            // Rows without a caret keep the same text column as rows with one.
            var gap = new Border { Width = 21, Height = 25, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
            DockPanel.SetDock(gap, Dock.Left);
            line.Children.Add(gap);
        }
        if (row.IsToolGroup && row.ToolGroup?.Previewable != false)
        {
            var examine = new Button
            {
                Content = "Examine in preview", Classes = { "quiet" }, FontSize = 12,
                Padding = new(6, 0), Height = 25, Margin = new(8, 0, 0, 0),
                Background = Brushes.Transparent, BorderThickness = new(0),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            examine.Bind(Button.ForegroundProperty, new DynamicResourceExtension("Link"));
            Avalonia.Automation.AutomationProperties.SetName(examine, "Examine in preview");
            examine.Click += (_, _) =>
            {
                if (TopLevel.GetTopLevel(examine) is MainWindow { DataContext: WorkspaceViewModel vm }) vm.ExamineToolGroup(row);
            };
            DockPanel.SetDock(examine, Dock.Right);
            line.Children.Add(examine);
        }
        toolStatus = new TextBlock
        {
            FontFamily = body.FontFamily, FontSize = 12, LineHeight = 25, Margin = new(10, 0, 0, 0),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top
        };
        DockPanel.SetDock(toolStatus, Dock.Right);
        line.Children.Add(toolStatus);
        line.Children.Add(markdown is { } panel ? panel : body);
        Child = line;
        Update(row); // apply status now that the status block exists
    }

    // Assistant Markdown rendering, matching the terminal's Glamour style in
    // source/clients/cli/internal/theme/markdown.go: headings Bright/bold
    // without markers, strong Bright/bold, emphasis italic, inline code in the
    // buffer code color, fenced code on the code-block canvas, links in the
    // buffer link color underlined, quotes on a lifted canvas, rules muted.
    private readonly record struct MarkdownRendering(bool ChatProse = false, TranscriptRow? LinkRow = null,
        bool DisplayOnly = false);

    internal static Control RenderDocument(string markdown)
    {
        var panel = new StackPanel { Spacing = 8 };
        BuildMarkdown(panel, MarkdownText.Parse(markdown), new(DisplayOnly: true));
        return panel;
    }

    private static void BuildMarkdown(StackPanel panel, IReadOnlyList<MarkdownBlock> blocks, MarkdownRendering rendering,
        string ink = "Body", double size = 16, double lineHeight = 25, Action<MarkdownBlock, Control?>? after = null)
    {
        panel.Children.Clear();
        foreach (var block in blocks)
        {
            var control = block switch
            {
                MarkdownParagraph p => (Control?)Prose(rendering, p.Runs, ink, size, lineHeight),
                MarkdownHeading h => (Control?)Heading(rendering, h),
                MarkdownCodeBlock c => (Control?)CodeBlock(c, displayOnly: rendering.DisplayOnly),
                MarkdownQuote q => (Control?)Quote(rendering, q.Runs, ink, size, lineHeight),
                MarkdownItem it => (Control?)Item(rendering, it, ink, size, lineHeight),
                MarkdownRule => (Control?)Rule(),
                MarkdownTable t => (Control?)Table(rendering, t, ink, size, lineHeight),
                _ => null,
            };
            if (control != null) panel.Children.Add(control);
            after?.Invoke(block, control);
        }
    }

    private static SelectableTextBlock Prose(MarkdownRendering rendering, IReadOnlyList<MarkdownRun> runs,
        string ink = "Body", double size = 16, double lineHeight = 25, bool bold = false)
    {
        var text = new SelectableTextBlock();
        text.FontSize = size;
        text.LineHeight = lineHeight;
        text.TextWrapping = TextWrapping.Wrap;
        text.Background = Brushes.Transparent;
        text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(ink));
        if (rendering.ChatProse) text.FontFamily = ChatTypography.Prose;
        AddRuns(text, runs, ink, bold, rendering.ChatProse);
        if (rendering.LinkRow is { } row && runs.Any(r => r.InteractiveLink != null))
            _ = new MarkdownLinkInteraction(text, row, runs);
        return text;
    }

    // User prompts stay literal text; only closed `code` spans become inline code
    // runs in the same block (same code font and color as assistant Markdown).
    private void SetPromptText(SelectableTextBlock text, string value, string ink)
    {
        if (MarkdownText.ParseCodeSpans(value) is not { } runs)
        {
            text.Inlines?.Clear();
            text.Text = value;
            return;
        }
        text.Text = null;
        text.Inlines ??= new InlineCollection();
        text.Inlines.Clear();
        AddRuns(text, runs, ink, bold: false, chatProse);
    }

    private static void AddRuns(SelectableTextBlock text, IReadOnlyList<MarkdownRun> runs, string ink, bool bold, bool chatProse)
    {
        foreach (var run in runs)
        {
            var inline = new Run { Text = run.Text };
            if (run.Code)
            {
                inline.FontFamily = new FontFamily("Menlo, Consolas, monospace");
                if (chatProse) inline.FontSize = ChatTypography.CodeSize; // code keeps its size beside larger prose
                inline.Bind(TextElement.ForegroundProperty, new DynamicResourceExtension("InlineCode"));
            }
            else if (run.Link)
            {
                inline.Bind(TextElement.ForegroundProperty, new DynamicResourceExtension("Link"));
                inline.TextDecorations = TextDecorations.Underline;
            }
            else
            {
                inline.Bind(TextElement.ForegroundProperty,
                    new DynamicResourceExtension(run.Style.HasFlag(MarkdownStyle.Strong) ? "Strong" : ink));
            }
            if (bold || run.Style.HasFlag(MarkdownStyle.Strong))
            {
                inline.FontWeight = FontWeight.Bold;
                if (chatProse && !run.Code) inline.FontVariations = ChatTypography.Bold;
            }
            if (run.Style.HasFlag(MarkdownStyle.Emphasis)) inline.FontStyle = FontStyle.Italic;
            text.Inlines!.Add(inline);
        }
    }

    private static SelectableTextBlock Heading(MarkdownRendering rendering, MarkdownHeading h)
    {
        var (size, lineHeight) = h.Level switch { 1 => (20d, 27d), 2 => (18d, 25d), _ => (17d, 24d) };
        return Prose(rendering, h.Runs, ink: "Gold", size: size, lineHeight: lineHeight, bold: true);
    }

    private static Border CodeBlock(MarkdownCodeBlock code, IReadOnlyList<ToolDetailText.Segment>? segments = null,
        bool displayOnly = false)
    {
        var inner = new StackPanel();
        var header = code.Fenced && !displayOnly ? new Grid { ColumnDefinitions = new("*,Auto") } : null;
        if (code.Language.Length != 0)
        {
            var label = new TextBlock
            {
                Text = code.Language, FontFamily = new FontFamily("Menlo, Consolas, monospace"), FontSize = 12
            };
            label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("InlineCode"));
            if (header is null) inner.Children.Add(label);
            else
            {
                label.TextTrimming = TextTrimming.CharacterEllipsis;
                label.Margin = new(0, 0, 6, 0);
                label.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
                header.Children.Add(label);
            }
        }
        if (header is not null)
        {
            var copy = new CodeCopyButton(code.Text);
            Grid.SetColumn(copy, 1);
            header.Children.Add(copy);
            inner.Children.Add(header);
        }
        var text = new SelectableTextBlock
        {
            FontFamily = "Menlo, Consolas, monospace", FontSize = 13, LineHeight = 19,
            TextWrapping = TextWrapping.Wrap, Background = Brushes.Transparent
        };
        text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Chat"));
        ToolDetailBlock.SetContent(text, code.Text, segments);
        inner.Children.Add(text);
        var border = new Border { Padding = new(12, 8), CornerRadius = new(6), Child = inner };
        border.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Canvas"));
        border.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Line"));
        border.BorderThickness = new(1);
        return border;
    }

    private static Border Quote(MarkdownRendering rendering, IReadOnlyList<MarkdownRun> runs, string ink, double size, double lineHeight)
    {
        var border = new Border
        {
            Padding = new(12, 6, 12, 6), CornerRadius = new(0, 4, 4, 0),
            Child = Prose(rendering, runs, ink, size, lineHeight)
        };
        border.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Surface"));
        border.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Orange"));
        border.BorderThickness = new(3, 0, 0, 0);
        return border;
    }

    private static SelectableTextBlock Item(MarkdownRendering rendering, MarkdownItem item, string ink, double size, double lineHeight)
    {
        var marker = item.Ordered ? $"{item.Marker}.  " : "•  ";
        var runs = new List<MarkdownRun> { new(marker) };
        runs.AddRange(item.Runs);
        var text = Prose(rendering, runs, ink, size, lineHeight);
        text.Margin = new(item.Indent * 16, 0, 0, 0);
        return text;
    }

    // Widest a single column grows before its cell text wraps.
    internal const double TableCellMaxWidth = 320;

    // Pipe tables: Auto-width grid columns align headers and cells; each cell
    // wraps at TableCellMaxWidth. The grid sits in a horizontal-only scroller,
    // so a wide table scrolls in place instead of widening the transcript row.
    private static ScrollViewer Table(MarkdownRendering rendering, MarkdownTable table, string ink, double size, double lineHeight)
    {
        var grid = new Grid { Name = "MarkdownTable" };
        int columns = table.Aligns.Count;
        for (int c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        var rows = new List<IReadOnlyList<IReadOnlyList<MarkdownRun>>> { table.Header };
        rows.AddRange(table.Rows);
        for (int r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (int c = 0; c < columns; c++)
            {
                var header = r == 0;
                var text = Prose(rendering, rows[r][c], ink, size, lineHeight, bold: header);
                text.MaxWidth = TableCellMaxWidth;
                text.TextAlignment = table.Aligns[c] switch
                {
                    MarkdownAlign.Center => TextAlignment.Center,
                    MarkdownAlign.Right => TextAlignment.Right,
                    _ => TextAlignment.Left
                };
                // Stretch to the column so alignment applies across the full column width.
                text.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
                var cell = new Border
                {
                    Padding = new(10, 4), Child = text,
                    BorderThickness = new(0, 0, c == columns - 1 ? 0 : 1, r == rows.Count - 1 ? 0 : 1)
                };
                cell.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Line"));
                if (header) cell.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Surface"));
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }
        var frame = new Border
        {
            Child = grid, BorderThickness = new(1), CornerRadius = new(4),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left
        };
        frame.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Line"));
        return new ScrollViewer
        {
            Content = frame,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
    }

    private static Border Rule()
    {
        var border = new Border { Height = 1, Margin = new(0, 4) };
        border.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Line"));
        return border;
    }
}
