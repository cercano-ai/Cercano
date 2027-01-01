using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.Styling;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace Cercano.Desktop;

// Phase 5 items 2-4: the centered organizer overlay. Built in code so MainWindow.axaml stays
// untouched. Steps: scope → (analyzing) → review → confirm. Tab cycles inside the card, Escape
// cancels analysis or closes, focus returns where it was. All state lives in WorkspaceViewModel.
public partial class MainWindow
{
    private Panel? organizerOverlay;
    private Border? organizerCard;
    private TextBlock? organizerHeading;
    private TextBlock? organizerMessage;
    private ContentControl? organizerBody;
    private WrapPanel? organizerButtons;
    private TextBlock? organizerSummary;
    private Button? organizerContinue;
    private IInputElement? organizerReturnFocus;
    private WorkspaceViewModel? organizerModel;
    private OrganizerStep renderedStep = OrganizerStep.Closed;
    private bool organizerEditing;
    private bool organizerNarrow;
    private string[]? organizerNextFocus; // where a menu action leaves focus after the redraw, best first

    internal Panel? ProjectOrganizerOverlay => organizerOverlay;
    internal bool ProjectOrganizerOpen => organizerOverlay?.IsVisible == true;

    /// <summary>Opens the organizer on its scope step. Does not analyze; that waits for the user.</summary>
    public void OpenProjectOrganizer(bool welcome = false)
    {
        if (DataContext is not WorkspaceViewModel model) return;
        if (model.OrganizerStep == OrganizerStep.Closed)
        {
            organizerReturnFocus = FocusManager?.GetFocusedElement();
            if (!model.OpenProjectOrganizer(welcome)) return;
        }
        EnsureOrganizerOverlay();
        Watch(model);
        ShowOrganizer(model);
        // However it was opened, the user has now seen it: do not offer it again for this agent.
        if (model.ShowOrganizerInvitation) model.AnswerOrganizerInvitation();
    }

    private void EnsureOrganizerOverlay()
    {
        if (organizerOverlay != null) return;
        organizerHeading = SettingsUi.Label("", "Strong", 20);
        organizerHeading.FontWeight = FontWeight.SemiBold;
        AutomationProperties.SetHeadingLevel(organizerHeading, 1);
        organizerMessage = SettingsUi.Text("", ink: "Warning");
        organizerMessage.IsVisible = false;
        AutomationProperties.SetLiveSetting(organizerMessage, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(organizerMessage, "Organizer status");
        organizerBody = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        organizerSummary = SettingsUi.Text("", ink: "Body");
        organizerSummary.IsVisible = false;
        AutomationProperties.SetLiveSetting(organizerSummary, AutomationLiveSetting.Polite);
        organizerButtons = SettingsUi.Flow();
        organizerButtons.HorizontalAlignment = HorizontalAlignment.Right;
        var grid = new Grid { RowDefinitions = new("Auto,Auto,*,Auto,Auto"), RowSpacing = 12 };
        grid.Children.Add(organizerHeading);
        Grid.SetRow(organizerMessage, 1);
        grid.Children.Add(organizerMessage);
        var scroll = new ScrollViewer { Content = organizerBody, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 2);
        grid.Children.Add(scroll);
        // Outside the scroller: the effect of an edit, or why Continue is off, is always in view.
        Grid.SetRow(organizerSummary, 3);
        grid.Children.Add(organizerSummary);
        Grid.SetRow(organizerButtons, 4);
        grid.Children.Add(organizerButtons);
        organizerCard = new Border
        {
            BorderThickness = new(1), CornerRadius = new(8), Padding = new(20), Margin = new(24),
            MaxWidth = 720, MaxHeight = 640, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = grid, Tag = "organizer-card",
        };
        SettingsUi.UseBodyFont(organizerCard);
        QuietButton.AddStyles(organizerCard.Styles);
        OrganizerStyles.AddFields(organizerCard.Styles);
        OrganizerStyles.AddSwitches(organizerCard.Styles);
        KeyboardNavigation.SetIsTabStop(organizerCard, false);
        organizerCard.Bind(Border.BackgroundProperty, organizerCard.GetResourceObservable("Deep"));
        organizerCard.Bind(Border.BorderBrushProperty, organizerCard.GetResourceObservable("Line"));
        AutomationProperties.SetName(organizerCard, "Organize projects");
        var dim = new Border { Opacity = 0.7 };
        dim.Bind(Border.BackgroundProperty, dim.GetResourceObservable("Deep"));
        organizerOverlay = new Panel { Name = "ProjectOrganizerOverlay", IsVisible = false, Children = { dim, organizerCard } };
        KeyboardNavigation.SetTabNavigation(organizerOverlay, KeyboardNavigationMode.Cycle);
        organizerOverlay.AddHandler(KeyDownEvent, OrganizerKeyDown, RoutingStrategies.Tunnel);
        organizerOverlay.SizeChanged += (_, e) => FitOrganizer(e.NewSize);
        ((Panel)MainSurface.Parent!).Children.Add(organizerOverlay);
        DataContextChanged += OrganizerContextChanged;
    }

    // Zoom and small windows leave less room: give it to the content.
    private void FitOrganizer(Size size)
    {
        var tight = size.Width < 560 || size.Height < 480;
        organizerCard!.Margin = new(tight ? 8 : 24);
        organizerCard.Padding = new(tight ? 12 : 20);
        var narrow = size.Width < 560;
        if (narrow == organizerNarrow) return;
        organizerNarrow = narrow;
        Dispatch(() =>
        {
            if (ProjectOrganizerOpen && organizerModel is { OrganizerStep: OrganizerStep.Review } model) RenderOrganizer(model, keepFocus: true);
        });
    }

    // The overlay belongs to the workspace it was opened for. Switching workspaces hides it without
    // closing that workspace's run, so its review and edits are still there when it comes back;
    // a workspace that already has an organizer open shows it from its own state.
    private void OrganizerContextChanged(object? sender, EventArgs e)
    {
        var next = DataContext as WorkspaceViewModel;
        if (ReferenceEquals(next, organizerModel)) return;
        if (organizerModel != null) organizerModel.PropertyChanged -= OrganizerModelChanged;
        organizerModel = null;
        HideOrganizer(); // focus returns to the opener when it is still usable, else the chat list
        if (next is not { OrganizerStep: not OrganizerStep.Closed }) return;
        Watch(next);
        ShowOrganizer(next);
    }

    private void Watch(WorkspaceViewModel model)
    {
        if (ReferenceEquals(organizerModel, model)) return;
        if (organizerModel != null) organizerModel.PropertyChanged -= OrganizerModelChanged;
        organizerModel = model;
        model.PropertyChanged += OrganizerModelChanged;
    }

    private void OrganizerModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not WorkspaceViewModel model || !ReferenceEquals(model, DataContext)) return;
        switch (e.PropertyName)
        {
            case nameof(WorkspaceViewModel.OrganizerStep):
                if (model.OrganizerStep == OrganizerStep.Closed) HideOrganizer();
                else if (model.OrganizerStep != renderedStep) ShowOrganizer(model);
                break;
            case nameof(WorkspaceViewModel.OrganizerMessage):
                if (ProjectOrganizerOpen) SetOrganizerMessage(model.OrganizerMessage);
                break;
            case nameof(WorkspaceViewModel.OrganizerReview) when !organizerEditing && ProjectOrganizerOpen:
                RenderOrganizer(model, keepFocus: true);
                break;
            case nameof(WorkspaceViewModel.OrganizerCandidateCount) when ProjectOrganizerOpen && model.OrganizerStep == OrganizerStep.Scope:
                RenderOrganizer(model, keepFocus: true);
                break;
        }
    }

    private void ShowOrganizer(WorkspaceViewModel model)
    {
        organizerOverlay!.IsVisible = true;
        MainSurface.IsEnabled = false;
        RenderOrganizer(model, keepFocus: false);
    }

    private void HideOrganizer()
    {
        if (organizerOverlay is not { IsVisible: true }) return;
        organizerOverlay.IsVisible = false;
        renderedStep = OrganizerStep.Closed;
        organizerBody!.Content = null;
        MainSurface.IsEnabled = !PreviewOverlay.IsVisible && !HelpOverlay.IsVisible;
        // A PROJECTS heading action lives in a recycled ChatList row: find it again once the sidebar has republished.
        if (organizerReturnFocus is Button { Name: "SidebarOrganizeProjects" or "SidebarNewProject" } heading)
        {
            var name = heading.Name!;
            organizerReturnFocus = null;
            Dispatcher.UIThread.Post(() =>
            {
                if (organizerOverlay is { IsVisible: true }) return;
                if (ProjectsHeadingAction(name) is not { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } action ||
                    !action.Focus(NavigationMethod.Tab))
                    ChatList.Focus();
            }, DispatcherPriority.Loaded);
            return;
        }
        if (organizerReturnFocus is not Control { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } control || !control.Focus())
            ChatList.Focus();
        organizerReturnFocus = null;
    }

    private void CloseOrganizer()
    {
        if (organizerModel is { } model && model.CloseProjectOrganizer()) HideOrganizer();
    }

    private void OrganizerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None || organizerModel is not { } model) return;
        // A menu opened from the card closes itself first.
        if (e.Source is Control { ContextMenu.IsOpen: true }) return;
        // Escape in an inline rename restores the name and keeps the organizer open.
        if (e.Source is Control { Tag: string tag } && tag.StartsWith("name:", StringComparison.Ordinal) &&
            model.OrganizerReview?.Group(tag["name:".Length..]) is { RenameFrom: { } before } group)
        {
            model.OrganizerReview.Rename(group.Key, before);
            EndRename(model, group);
            e.Handled = true;
            return;
        }
        if (model.OrganizerStep == OrganizerStep.Analyzing) model.CancelOrganizerAnalysis();
        else CloseOrganizer();
        e.Handled = true;
    }

    private void SetOrganizerMessage(string? text)
    {
        organizerMessage!.Text = text ?? "";
        organizerMessage.IsVisible = !string.IsNullOrEmpty(text);
    }

    private void RenderOrganizer(WorkspaceViewModel model, bool keepFocus)
    {
        var focused = keepFocus ? FocusManager?.GetFocusedElement() as Control : null;
        var next = organizerNextFocus ?? (focused?.Tag is string tag ? [tag] : []);
        // A mouse click that redraws keeps focus on its control without turning on the keyboard ring.
        var method = organizerNextFocus == null && focused is QuietButton && !focused.Classes.Contains(":focus-visible")
            ? NavigationMethod.Unspecified : NavigationMethod.Tab;
        var moved = organizerNextFocus != null;
        organizerNextFocus = null;
        renderedStep = model.OrganizerStep;
        organizerButtons!.Children.Clear();
        organizerSummary!.IsVisible = false;
        organizerContinue = null;
        organizerCard!.Focusable = model is { OrganizerStep: OrganizerStep.Scope, OrganizerWelcome: true };
        SetOrganizerMessage(model.OrganizerMessage);
        Control? first;
        switch (model.OrganizerStep)
        {
            case OrganizerStep.Scope: first = RenderScope(model); break;
            case OrganizerStep.Analyzing: first = RenderAnalyzing(model); break;
            case OrganizerStep.Review: first = RenderReview(model); break;
            case OrganizerStep.Confirm or OrganizerStep.Applying: first = RenderConfirm(model); break;
            default: return;
        }
        Dispatch(() =>
        {
            foreach (var tag in next)
            {
                if (Find(organizerCard!, tag) is not { } again || !again.Focus(method)) continue;
                if (moved && again is TextBox box) box.SelectAll();
                return;
            }
            first?.Focus(NavigationMethod.Tab);
        });
    }

    private static void Dispatch(Action action) => Avalonia.Threading.Dispatcher.UIThread.Post(action);

    private static Control? Find(Control root, string tag)
    {
        if (root.Tag as string == tag && root.IsEffectivelyEnabled && root.IsEffectivelyVisible) return root;
        foreach (var child in root.GetLogicalChildren().OfType<Control>())
            if (Find(child, tag) is { } hit) return hit;
        return null;
    }

    private Button OrganizerButton(string text, ActionKind kind, string tag, Action click, bool enabled = true)
    {
        var button = OrganizerAction(text, text, tag, click);
        button.As(kind).IsEnabled = enabled;
        organizerButtons!.Children.Add(button);
        return button;
    }

    private static Button OrganizerAction(string text, string name, string tag, Action? click = null)
    {
        var button = SettingsUi.ActionButton(new Button { Content = text, Tag = tag });
        AutomationProperties.SetName(button, name);
        if (click != null) button.Click += (_, _) => click();
        return button;
    }

    private static readonly Geometry ArrowRight = Geometry.Parse("M6,3.5 L10.5,8 L6,12.5");
    private static readonly Geometry ArrowDown = Geometry.Parse("M3.5,6 L8,10.5 L12.5,6");
    private static readonly Geometry EllipsisIcon = Geometry.Parse(
        "M2,8 a1,1 0 1 0 2,0 a1,1 0 1 0 -2,0 Z M7,8 a1,1 0 1 0 2,0 a1,1 0 1 0 -2,0 Z M12,8 a1,1 0 1 0 2,0 a1,1 0 1 0 -2,0 Z");
    private static readonly Geometry MoveToFolderIcon = Geometry.Parse(
        "M1.5,13 V3 H6 L7.5,5 H14.5 V13 Z M5,9 H11 M8.8,6.8 L11,9 L8.8,11.2");

    // An arrow (right when closed, down when open) and a label; clicking anywhere on them toggles.
    private static Button Disclosure(Control label, bool open, string name, string tip, string tag, Action toggle)
    {
        var content = SettingsUi.Columns("Auto,*", Icon(open ? ArrowDown : ArrowRight), label);
        content.ColumnSpacing = 8;
        return Quiet(new QuietButton { Content = content, Expanded = open }, name, tip, tag, toggle);
    }

    // Only an arrow and a label, in every state: no tint, ring, outline or fill when open, hovered,
    // pressed or focused. Keyboard focus underlines the label; the whole area stays clickable.
    private static Button PlainDisclosure(Control label, bool open, string name, string tip, string tag, Action toggle)
    {
        var underline = new Border { Name = QuietButton.UnderlineName, Height = 2, Margin = new(0, 1, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch, IsHitTestVisible = false };
        var text = new Grid { RowDefinitions = new("Auto,Auto"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(underline, 1);
        text.Children.Add(label);
        text.Children.Add(underline);
        var content = SettingsUi.Columns("Auto,Auto", Icon(open ? ArrowDown : ArrowRight), text);
        content.ColumnSpacing = 8;
        return Quiet(new QuietButton(plain: true) { Content = content, Expanded = open }, name, tip, tag, toggle);
    }

    private static Button IconAction(Geometry icon, string tip, string name, string tag) =>
        Quiet(new QuietButton { Content = Icon(icon) }, name, tip, tag);

    private static Button Quiet(QuietButton button, string name, string tip, string tag, Action? click = null)
    {
        button.Tag = tag;
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, tip);
        if (click != null) button.Click += (_, _) => click();
        return button;
    }

    // Stroke colors come from QuietButton's styles, so icons follow the theme and hover.
    private static ShapePath Icon(Geometry data) => new()
    {
        Data = data, Width = 16, Height = 16, StrokeThickness = 1.5, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
    };

    // A button with nothing drawn around it at rest. Hover tints it; keyboard focus draws a ring inside
    // its own bounds, because the shared action style's ring sits 3px outside and the scroller clips it.
    private sealed class QuietButton : Button
    {
        private const double Ring = 2, Pad = 6;
        internal const double LabelInset = Ring + Pad + 16 + 8; // ring, padding, arrow, gap

        private static readonly FuncControlTemplate<Button> Bare = new((_, scope) => new Panel
        {
            Background = Brushes.Transparent, // the whole area is clickable
            Cursor = new Cursor(StandardCursorType.Hand),
            Children =
            {
                new Border { Name = "PART_Tint", CornerRadius = new(5) }.RegisterInNameScope(scope),
                new Border
                {
                    Name = "PART_Ring", CornerRadius = new(5), BorderThickness = new(Ring), Padding = new(Pad, 4),
                    Child = new ContentPresenter { Name = "PART_Label", VerticalAlignment = VerticalAlignment.Center, [!ContentPresenter.ContentProperty] = new TemplateBinding(ContentProperty) }
                        .RegisterInNameScope(scope),
                }.RegisterInNameScope(scope),
            },
        });

        // No tint and no ring at all: the same padding and hit area, but nothing to draw a box with.
        private static readonly FuncControlTemplate<Button> Plain = new((_, scope) => new Panel
        {
            Background = Brushes.Transparent, // the whole area is clickable
            Cursor = new Cursor(StandardCursorType.Hand),
            Children =
            {
                new ContentPresenter
                {
                    Name = "PART_Label", Margin = new(Ring + Pad, Ring + 4), VerticalAlignment = VerticalAlignment.Center,
                    [!ContentPresenter.ContentProperty] = new TemplateBinding(ContentProperty),
                }.RegisterInNameScope(scope),
            },
        });

        internal const string UnderlineName = "PART_Underline";

        /// <summary>Open or closed for a disclosure; null for a plain action.</summary>
        internal bool? Expanded { get; init; }

        protected override Type StyleKeyOverride => typeof(Button);

        internal QuietButton(bool plain = false)
        {
            Classes.Add("organizer-quiet");
            if (plain) Classes.Add("organizer-plain");
            Template = plain ? Plain : Bare;
            MinWidth = MinHeight = 32;
            VerticalAlignment = VerticalAlignment.Center;
            HorizontalAlignment = HorizontalAlignment.Stretch;
            FocusAdorner = null;
            RenderTransform = null; // Fluent shrinks pressed buttons
        }

        protected override AutomationPeer OnCreateAutomationPeer() =>
            Expanded == null ? base.OnCreateAutomationPeer() : new DisclosurePeer(this);

        internal static void AddStyles(Styles styles)
        {
            static Selector Self(Selector? x, string state = "") =>
                state.Length == 0 ? x.OfType<Button>().Class("organizer-quiet") : x.OfType<Button>().Class("organizer-quiet").Class(state);
            void Add(Func<Selector?, Selector> selector, AvaloniaProperty property, object value) =>
                styles.Add(new Style(selector) { Setters = { new Setter(property, value) } });
            var (muted, strong) = (new DynamicResourceExtension("Muted"), new DynamicResourceExtension("Strong"));
            Add(x => Self(x).Descendant().OfType<ShapePath>(), ShapePath.StrokeProperty, muted);
            Add(x => Self(x).Template().Name("PART_Tint"), Border.BackgroundProperty, new DynamicResourceExtension("Line"));
            Add(x => Self(x).Template().Name("PART_Tint"), OpacityProperty, 0d);
            foreach (var state in new[] { ":pointerover", ":focus-visible" })
                Add(x => Self(x, state).Descendant().OfType<ShapePath>(), ShapePath.StrokeProperty, strong);
            Add(x => Self(x, ":pointerover").Template().Name("PART_Tint"), OpacityProperty, 0.45);
            Add(x => Self(x, ":pressed").Template().Name("PART_Tint"), OpacityProperty, 0.7);
            Add(x => Self(x, ":focus-visible").Template().Name("PART_Ring"), Border.BorderBrushProperty, new DynamicResourceExtension("Gold"));
            // A plain disclosure shows keyboard focus only as a line beneath its label.
            Add(x => Self(x, ":focus-visible").Class("organizer-plain").Descendant().Name(UnderlineName), Border.BackgroundProperty, new DynamicResourceExtension("Gold"));
        }

        // Tells assistive technology that the button opens and closes a section, and which it is now.
        private sealed class DisclosurePeer(QuietButton owner) : ButtonAutomationPeer(owner), IExpandCollapseProvider
        {
            public ExpandCollapseState ExpandCollapseState => owner.Expanded == true ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
            public bool ShowsMenu => false;
            public void Expand() { if (owner.Expanded == false) owner.OnClick(); }
            public void Collapse() { if (owner.Expanded == true) owner.OnClick(); }
        }
    }

    private static TextBlock OrganizerText(string text, bool muted = false) => SettingsUi.Text(text, ink: muted ? "Muted" : "Body");

    // ---- scope ----

    private Control? RenderScope(WorkspaceViewModel model)
    {
        organizerHeading!.Text = "Organize projects";
        var scope = model.OrganizerScope;
        Control Option(string label, string detail, string tag, bool value, Func<OrganizerScope, bool, OrganizerScope> set)
        {
            var toggle = new ToggleSwitch { IsChecked = value, Tag = tag, OnContent = "", OffContent = "" };
            toggle.IsCheckedChanged += (_, _) => model.OrganizerScope = set(model.OrganizerScope, toggle.IsChecked == true);
            return SettingsUi.Row(label, detail, toggle);
        }
        var panel = SettingsUi.Stack(14, OrganizerText(model.OrganizerWelcome ? model.OrganizerWelcomeText
            : "Organize projects suggests where unfiled chats belong."));
        // The welcome already gives the count; repeat it only once the user widens the scope.
        if (!model.OrganizerWelcome || scope.IncludeArchived)
            panel.Children.Add(OrganizerText(model.OrganizerCandidateCount == 1 ? "1 unfiled chat is in scope." : $"{model.OrganizerCandidateCount} unfiled chats are in scope."));
        panel.Children.Add(SettingsUi.Group("Privacy and review",
            OrganizerText((scope.IncludeRecaps ? "The model sees chat titles, folder names, project names and saved recaps." : "The model sees only chat titles, folder names and project names.") +
                " It never reads transcripts or files."),
            OrganizerText("You review every suggestion first. Nothing changes until you choose Apply.")));
        var open = model.OrganizerAdvanced;
        var advanced = PlainDisclosure(OrganizerText("Advanced"), open, "Advanced options", open ? "Hide advanced options" : "Show advanced options", "scope-advanced", () =>
        {
            model.OrganizerAdvanced = !model.OrganizerAdvanced;
            RenderOrganizer(model, keepFocus: true);
        });
        advanced.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(advanced);
        if (open)
            panel.Children.Add(SettingsUi.Group("For this run only",
                Option("Match chats to existing projects", "", "scope-existing", scope.MatchExisting, (s, v) => s with { MatchExisting = v }),
                Option("Suggest new projects", "", "scope-new", scope.SuggestNew, (s, v) => s with { SuggestNew = v }),
                Option("Include archived chats", "", "scope-archived", scope.IncludeArchived, (s, v) => s with { IncludeArchived = v }),
                Option("Include saved recaps", "Lets the model see the short recaps saved with your chats.", "scope-recaps", scope.IncludeRecaps, (s, v) => s with { IncludeRecaps = v })));
        if (!scope.Valid) panel.Children.Add(SettingsUi.Text("Choose at least one kind of suggestion.", ink: "Warning"));
        organizerBody!.Content = panel;
        OrganizerButton(model.OrganizerWelcome ? "Skip" : "Cancel", ActionKind.Secondary, "organizer-cancel", CloseOrganizer);
        if (model.OrganizerReview != null)
            OrganizerButton("Back to review", ActionKind.Secondary, "organizer-resume", () => model.ResumeOrganizerReview());
        var analyze = OrganizerButton(model.OrganizerCanRetry ? "Try again" : "Analyze", ActionKind.Primary, "organizer-analyze",
            () => _ = model.AnalyzeProjectsAsync(), scope.Valid && model.OrganizerCandidateCount > 0 && model.CanUseProjectOrganizer);
        // The welcome opens unasked, perhaps mid-keystroke: focus the card, so a stray Enter or
        // Space neither starts an analysis nor skips. Tab reaches the buttons.
        if (model.OrganizerWelcome)
        {
            AutomationProperties.SetHelpText(organizerCard!, model.OrganizerWelcomeText);
            return organizerCard;
        }
        AutomationProperties.SetHelpText(organizerCard!, null);
        analyze.IsDefault = true;
        return analyze.IsEnabled ? analyze : advanced;
    }

    private Control? RenderAnalyzing(WorkspaceViewModel model)
    {
        organizerHeading!.Text = "Analyzing…";
        var progress = new ProgressBar { IsIndeterminate = true, Height = 4 };
        progress.Bind(ProgressBar.ForegroundProperty, new DynamicResourceExtension("Lime"));
        progress.Bind(ProgressBar.BackgroundProperty, new DynamicResourceExtension("Line"));
        AutomationProperties.SetName(progress, "Analyzing");
        organizerBody!.Content = new StackPanel
        {
            Spacing = 8,
            Children = { OrganizerText("Looking for projects that fit your chats. You review every suggestion, and nothing changes until you choose Apply."), progress },
        };
        return OrganizerButton("Cancel analysis", ActionKind.Secondary, "organizer-cancel-analysis", model.CancelOrganizerAnalysis);
    }

    // ---- review ----

    private Control? RenderReview(WorkspaceViewModel model)
    {
        organizerHeading!.Text = "Review suggestions";
        if (model.OrganizerReview is not { } review) return null;
        var panel = SettingsUi.Stack(18, OrganizerText("These are suggested projects for your unfiled chats. Select a project to show or hide its suggested chats. " +
            "Use the folder icon to move one chat, or the ellipsis icon to move all of a project’s suggested chats, rename or exclude. " +
            "Only the chats listed here move. Chats already in your projects stay where they are. Nothing changes until you choose Apply."));
        if (review.Truncated) panel.Children.Add(OrganizerText("Only part of your history was analyzed. Run again later for the rest.", muted: true));
        void AddSection(string title, IEnumerable<Control> rows)
        {
            var all = rows.ToArray();
            if (all.Length != 0) panel.Children.Add(SettingsUi.Group(title, all));
        }
        // Every existing project is listed: those with suggestions first, then the rest by name.
        var existing = review.ExistingGroups.Select(g => GroupRow(model, review, g))
            .Concat(review.ProjectsWithoutSuggestions.Select(p => EmptyProjectRow(review, p))).ToList();
        if (existing.Count != 0 && !review.Scope.MatchExisting)
            existing.Insert(0, OrganizerText("Shown for reference. Matching existing projects was off for this analysis, so chats cannot move here."));
        AddSection("Existing projects", existing);
        AddSection("New projects", review.NewGroups.Select(g => GroupRow(model, review, g)));
        if (review.NeedsReview.Count != 0)
        {
            var section = LooseGroup(model, review, "Needs review", "Cercano could not place these chats. They stay unfiled unless you move them.", review.NeedsReview);
            // Set apart from the suggestions: these chats are not part of what Apply moves.
            SettingsUi.Ink((TextBlock)section.Children[0], "Warning");
            var card = (Border)section.Children[1];
            card.BorderThickness = new(1);
            card.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Warning"));
            panel.Children.Add(section);
        }
        if (review.LeftUnfiled.Count != 0)
            panel.Children.Add(LooseGroup(model, review, "Left unfiled", "You chose to leave these chats out. They stay unfiled.", review.LeftUnfiled));
        organizerBody!.Content = panel;
        OrganizerButton("Back", ActionKind.Secondary, "organizer-back", () => model.OrganizerBack());
        OrganizerButton("Cancel", ActionKind.Secondary, "organizer-cancel", CloseOrganizer);
        organizerContinue = OrganizerButton("Continue", ActionKind.Primary, "organizer-continue", () => model.OrganizerContinue());
        UpdateReviewSummary(review);
        var first = review.Groups.FirstOrDefault();
        return (first == null ? null : Find(panel, first.RenameFrom == null ? $"expand:{first.Key}" : $"name:{first.Key}")) ?? organizerContinue;
    }

    private void UpdateReviewSummary(OrganizerReview review)
    {
        var summary = review.Summarize();
        organizerContinue!.IsEnabled = summary.CanApply;
        organizerSummary!.IsVisible = true;
        SettingsUi.Ink(organizerSummary, summary.CanApply ? "Body" : "Warning");
        organizerSummary.Text = summary.Problems.Count != 0 ? string.Join(" ", summary.Problems)
            : summary.ChatsToMove == 0 ? "No chats would move. Include a group or move a chat to continue."
            : $"{Chats(summary.ChatsToMove)} would move; {Chats(summary.LeftUnfiled)} would stay unfiled.";
    }

    private static string Chats(int n) => n == 1 ? "1 chat" : $"{n} chats";

    private static string Additions(int n) => n == 0 ? "No suggested additions" : n == 1 ? "1 suggested addition" : $"{n} suggested additions";

    // An existing project with nothing suggested: text only, with nothing to open or act on.
    private static Control EmptyProjectRow(OrganizerReview review, ProjectInfo project)
    {
        var row = SettingsUi.Stack(4, SettingsUi.Text(project.Name, 16, "Muted"), SettingsUi.Text(Additions(0)));
        // Matching being off covers every project and is explained once, above the rows.
        if (review.Scope.MatchExisting && !review.CanTarget(project.Id))
            row.Children.Add(SettingsUi.Text("Not in this analysis. Analyze again to move chats here."));
        row.Margin = new(QuietButton.LabelInset, 4, 0, 4); // in line with the other rows' labels
        row.Tag = $"project:{project.Id}";
        return row;
    }

    // One destination: its name, kind and chat count, with the chat list and other edits a step away.
    private Control GroupRow(WorkspaceViewModel model, OrganizerReview review, OrganizerGroup group)
    {
        var display = OrganizerReview.DisplayName(group);
        var isNew = group.Kind == OrganizerGroupKind.New;
        var detail = SettingsUi.Text((isNew ? $"New · {Chats(group.Chats.Count)}" : Additions(group.Chats.Count)) + (group.Included ? "" : " · Excluded, stays unfiled"));
        var more = IconAction(EllipsisIcon, "More actions", $"More actions for {display}", $"more:{group.Key}");
        // Items are read when the menu opens, so a rename typed since the last redraw shows.
        Menu(more, () => GroupActions(model, review, group));
        // The arrow and the whole label toggle the chat list. While renaming, the name is a field above.
        var label = group.RenameFrom != null ? (Control)detail
            : SettingsUi.Stack(4, SettingsUi.Text(display, 16, group.Included ? "Strong" : "Muted"), detail);
        var expand = Disclosure(label, group.Expanded, $"Chats in {display}", group.Expanded ? "Hide chats" : "Show chats", $"expand:{group.Key}", () =>
        {
            group.Expanded = !group.Expanded;
            model.OrganizerEdited();
        });
        AutomationProperties.SetHelpText(expand, detail.Text);
        Control row = SettingsUi.Columns("*,Auto", expand, more);
        if (group.RenameFrom != null) row = SettingsUi.Stack(8, RenameField(model, review, group), row);
        if (!group.Expanded)
        {
            row.Tag = $"group:{group.Key}";
            return row;
        }
        var chats = SettingsUi.Stack(6, group.Chats.Select(c => ChatRow(model, review, c)).ToArray());
        chats.Margin = new(organizerNarrow ? 0 : QuietButton.LabelInset, 0, 0, 0); // in line with the label
        var open = SettingsUi.Stack(12, row, chats);
        open.Tag = $"group:{group.Key}";
        return open;
    }

    private IEnumerable<MenuEntry> GroupActions(WorkspaceViewModel model, OrganizerReview review, OrganizerGroup group)
    {
        if (group.Kind == OrganizerGroupKind.New && group.RenameFrom == null)
            yield return new("Rename…", () =>
            {
                group.RenameFrom = group.Name;
                Edited(model, $"name:{group.Key}");
            });
        var targets = review.GroupDestinations(group.Key).Select(d => new MenuEntry(d.Label,
            () => Edited(model, $"more:{(review.MoveAll(group.Key, d) ?? group).Key}"))).ToArray();
        if (targets.Length != 0)
            yield return new("Move all chats to…", null, targets, $"Moves only the {Chats(group.Chats.Count)} suggested here." +
                (group.Kind == OrganizerGroupKind.Existing ? $" Chats already in {group.Name} stay there." : ""));
        yield return new(group.Included ? "Exclude" : "Include", () =>
        {
            review.SetIncluded(group.Key, !group.Included);
            Edited(model, $"more:{group.Key}");
        });
    }

    private Control RenameField(WorkspaceViewModel model, OrganizerReview review, OrganizerGroup group)
    {
        var box = SettingsUi.Field(new TextBox { Text = group.Name, PlaceholderText = "Project name", Tag = $"name:{group.Key}", Margin = new(0, 0, 8, 0) }, double.NaN);
        AutomationProperties.SetName(box, "New project name");
        AutomationProperties.SetHelpText(box, "Enter keeps the name. Escape restores the previous one.");
        // Typing updates the summary without a redraw, which would lose the caret.
        box.TextChanged += (_, _) =>
        {
            if (group.RenameFrom == null) return;
            review.Rename(group.Key, box.Text ?? "");
            organizerEditing = true;
            try { model.OrganizerEdited(); } finally { organizerEditing = false; }
            if (organizerContinue != null) UpdateReviewSummary(review);
        };
        void Done()
        {
            review.Rename(group.Key, box.Text ?? "");
            if (!string.IsNullOrWhiteSpace(group.Name)) EndRename(model, group);
            else box.Focus(); // a name is required; the summary says so
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None) return;
            e.Handled = true;
            Done();
        };
        return SettingsUi.Columns("*,Auto", box, OrganizerAction("Done", "Done renaming", $"rename-done:{group.Key}", Done));
    }

    private void EndRename(WorkspaceViewModel model, OrganizerGroup group)
    {
        group.RenameFrom = null;
        Edited(model, $"more:{group.Key}");
    }

    // Redraws after an edit made from a menu or field that is gone by then, and says where focus goes.
    private void Edited(WorkspaceViewModel model, params string[] focus)
    {
        organizerNextFocus = focus;
        model.OrganizerEdited();
        organizerNextFocus = null;
    }

    private StackPanel LooseGroup(WorkspaceViewModel model, OrganizerReview review, string title, string note, IReadOnlyList<string> chats) =>
        SettingsUi.Group($"{title} ({chats.Count})", OrganizerText(note), SettingsUi.Stack(6, chats.Select(c => ChatRow(model, review, c)).ToArray()));

    private Control ChatRow(WorkspaceViewModel model, OrganizerReview review, string chatId)
    {
        var title = review.Title(chatId);
        var folder = review.Chat(chatId)?.Project is { Length: > 0 } dir ? Path.GetFileName(dir.TrimEnd('/', '\\')) : "";
        var move = IconAction(MoveToFolderIcon, "Move chat to…", $"Move {title} to…", $"move:{chatId}");
        Menu(move, () =>
        {
            var entries = review.Destinations(chatId).Select(d => new MenuEntry(d.Label, () => MoveChat(model, review, chatId, d)));
            return review.CanCreateProject(chatId)
                ? entries.Prepend(new("Create new project…", () => Dispatch(() => _ = CreateOrganizerProjectAsync(model, review, chatId))))
                : entries;
        });
        var label = OrganizerText(folder.Length == 0 ? title : $"{title} · {folder}");
        label.Margin = new(0, 0, 12, 0);
        return SettingsUi.Columns("*,Auto", label, move);
    }

    // Focus stays in the list being worked through, else follows the chat.
    private void MoveChat(WorkspaceViewModel model, OrganizerReview review, string chatId, OrganizerDestination to)
    {
        var from = review.PlaceOf(chatId);
        var list = (from == OrganizerReview.NeedsReviewKey ? review.NeedsReview : from == OrganizerReview.UnfiledKey ? review.LeftUnfiled
            : review.Group(from ?? "")?.Chats ?? []).ToList();
        var index = list.IndexOf(chatId);
        list.Remove(chatId);
        review.Move(chatId, to);
        var focus = new List<string>();
        if (list.Count != 0) focus.Add($"move:{list[Math.Clamp(index, 0, list.Count - 1)]}");
        focus.AddRange([$"move:{chatId}", $"expand:{review.PlaceOf(chatId)}"]);
        Edited(model, [.. focus]);
    }

    // Asks for a name, then adds a draft project holding only this chat. Like every other review edit it
    // stays in the review: nothing is written until Apply.
    private async Task CreateOrganizerProjectAsync(WorkspaceViewModel model, OrganizerReview review, string chatId)
    {
        bool Current() => ProjectOrganizerOpen && ReferenceEquals(organizerModel, model) && model.OrganizerStep == OrganizerStep.Review &&
            ReferenceEquals(model.OrganizerReview, review) && review.CanCreateProject(chatId);
        if (!Current()) return;
        var box = SettingsUi.Field(new TextBox { PlaceholderText = "Project name", Tag = "create-name" }, double.NaN);
        AutomationProperties.SetName(box, "Project name");
        AutomationProperties.SetHelpText(box, "Enter creates the draft project. Escape cancels.");
        var problem = SettingsUi.Text("", ink: "Warning");
        problem.IsVisible = false;
        AutomationProperties.SetLiveSetting(problem, AutomationLiveSetting.Polite);
        var cancel = OrganizerAction("Cancel", "Cancel", "create-cancel");
        cancel.IsCancel = true;
        var create = OrganizerAction("Create", "Create project", "create-confirm").As(ActionKind.Primary);
        create.IsDefault = true;
        create.IsEnabled = false;
        var buttons = SettingsUi.Flow(cancel, create);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var panel = SettingsUi.Stack(12, OrganizerText($"“{review.Title(chatId)}” moves into this project. Nothing changes until you choose Apply."),
            box, problem, buttons);
        panel.Margin = new(20);
        var dialog = new Window
        {
            Title = "Create new project", Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel,
        };
        SettingsUi.UseBodyFont(panel);
        OrganizerStyles.AddFields(dialog.Styles);
        dialog.Bind(BackgroundProperty, new DynamicResourceExtension("Deep"));
        dialog.Bind(ForegroundProperty, new DynamicResourceExtension("Body"));
        void Show(string? text)
        {
            problem.Text = text ?? "";
            problem.IsVisible = text != null;
            create.IsEnabled = text == null;
        }
        box.TextChanged += (_, _) => Show(review.NewNameProblem(box.Text ?? ""));
        dialog.Opened += (_, _) => box.Focus(NavigationMethod.Tab);
        cancel.Click += (_, _) => dialog.Close();
        create.Click += (_, _) =>
        {
            // A refresh can change the review, or file this chat elsewhere, while the dialog is open.
            if (!Current()) Show("This review changed. Cancel and try again.");
            else if (review.NewNameProblem(box.Text ?? "") is { } reason) Show(reason);
            else if (review.CreateProject(chatId, box.Text ?? "") is { } group)
            {
                // Focus follows the chat, so the result is in view rather than the next chat to review.
                Edited(model, $"move:{chatId}", $"expand:{group.Key}");
                dialog.Close(true);
                Dispatch(() => // after the redraw's focus, which scrolls only to the chat's button
                {
                    organizerCard!.UpdateLayout();
                    Find(organizerCard, $"group:{group.Key}")?.BringIntoView();
                });
            }
        };
        if (!await dialog.ShowDialog<bool>(this) && ProjectOrganizerOpen && Find(organizerCard!, $"move:{chatId}") is { } opener)
            opener.Focus(NavigationMethod.Tab);
    }

    private sealed record MenuEntry(string Label, Action? Pick, IReadOnlyList<MenuEntry>? Children = null, string? Help = null);

    // Attaches a menu to the button whose items are rebuilt from current review data each time it
    // opens (button activation or the platform context gesture). Nothing is redrawn, so focus stays put.
    private static void Menu(Button button, Func<IEnumerable<MenuEntry>> items)
    {
        var menu = new ContextMenu();
        OrganizerStyles.Theme(menu);
        static MenuItem Build(MenuEntry entry)
        {
            var item = new MenuItem { Header = entry.Label };
            AutomationProperties.SetName(item, entry.Label);
            if (entry.Help != null) AutomationProperties.SetHelpText(item, entry.Help);
            foreach (var child in entry.Children ?? []) item.Items.Add(Build(child));
            if (entry.Pick is { } pick) item.Click += (_, _) => pick();
            return item;
        }
        void Fill()
        {
            menu.Items.Clear();
            foreach (var entry in items()) menu.Items.Add(Build(entry));
        }
        Fill();
        menu.Opening += (_, _) => Fill();
        button.ContextMenu = menu;
        button.Click += (_, _) =>
        {
            Fill();
            menu.Open(button);
        };
    }

    // ---- confirm ----

    private Control? RenderConfirm(WorkspaceViewModel model)
    {
        var applying = model.OrganizerStep == OrganizerStep.Applying;
        organizerHeading!.Text = applying ? "Applying…" : "Confirm changes";
        if (model.OrganizerReview is not { } review) return null;
        var summary = review.Summarize();
        var panel = SettingsUi.Stack(8);
        if (summary.ProjectsToCreate.Count != 0)
        {
            panel.Children.Add(SettingsUi.Heading($"Create {(summary.ProjectsToCreate.Count == 1 ? "1 project" : $"{summary.ProjectsToCreate.Count} projects")}"));
            foreach (var name in summary.ProjectsToCreate) panel.Children.Add(OrganizerText("• " + name));
        }
        panel.Children.Add(SettingsUi.Heading($"Move {Chats(summary.ChatsToMove)}"));
        foreach (var (name, chats, isNew) in summary.Destinations) panel.Children.Add(OrganizerText($"• {name}{(isNew ? " (new)" : "")}: {Chats(chats)}"));
        panel.Children.Add(SettingsUi.Heading("Not moved"));
        panel.Children.Add(OrganizerText($"Needs review: {Chats(summary.NeedsReview)}. Excluded: {Chats(summary.Excluded)}. " +
            $"In total {Chats(summary.LeftUnfiled)} stay unfiled."));
        panel.Children.Add(OrganizerText("Apply makes these changes as one step. Cmd/Ctrl+Z (outside text fields) can reverse it.", muted: true));
        organizerBody!.Content = panel;
        OrganizerButton("Back", ActionKind.Secondary, "organizer-back", () => model.OrganizerBack(), !applying);
        OrganizerButton("Cancel", ActionKind.Secondary, "organizer-cancel", CloseOrganizer, !applying);
        var apply = OrganizerButton(model.OrganizerApplyPending ? "Try Apply again" : "Apply", ActionKind.Primary, "organizer-apply",
            () => _ = model.ApplyProjectOrganizerAsync(), !applying && summary.CanApply);
        return apply.IsEnabled ? apply : null;
    }
}
