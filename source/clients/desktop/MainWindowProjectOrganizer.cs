using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;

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
    private StackPanel? organizerButtons;
    private TextBlock? organizerSummary;
    private Button? organizerContinue;
    private IInputElement? organizerReturnFocus;
    private WorkspaceViewModel? organizerModel;
    private OrganizerStep renderedStep = OrganizerStep.Closed;
    private bool organizerEditing;

    internal Panel? ProjectOrganizerOverlay => organizerOverlay;
    internal bool ProjectOrganizerOpen => organizerOverlay?.IsVisible == true;

    /// <summary>Opens the organizer on its scope step. Does not analyze; that waits for the user.</summary>
    public void OpenProjectOrganizer()
    {
        if (DataContext is not WorkspaceViewModel model) return;
        if (model.OrganizerStep == OrganizerStep.Closed)
        {
            organizerReturnFocus = FocusManager?.GetFocusedElement();
            if (!model.OpenProjectOrganizer()) return;
        }
        EnsureOrganizerOverlay();
        Watch(model);
        ShowOrganizer(model);
    }

    private void EnsureOrganizerOverlay()
    {
        if (organizerOverlay != null) return;
        organizerHeading = new TextBlock { FontSize = 20, TextWrapping = TextWrapping.Wrap };
        organizerHeading.Bind(TextBlock.ForegroundProperty, organizerHeading.GetResourceObservable("Gold"));
        AutomationProperties.SetHeadingLevel(organizerHeading, 1);
        organizerMessage = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        AutomationProperties.SetLiveSetting(organizerMessage, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(organizerMessage, "Organizer status");
        organizerBody = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        organizerButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var grid = new Grid { RowDefinitions = new("Auto,Auto,*,Auto"), RowSpacing = 12 };
        grid.Children.Add(organizerHeading);
        Grid.SetRow(organizerMessage, 1);
        grid.Children.Add(organizerMessage);
        var scroll = new ScrollViewer { Content = organizerBody, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 2);
        grid.Children.Add(scroll);
        Grid.SetRow(organizerButtons, 3);
        grid.Children.Add(organizerButtons);
        organizerCard = new Border
        {
            BorderThickness = new(1), CornerRadius = new(8), Padding = new(20), Margin = new(24),
            MaxWidth = 720, MaxHeight = 640, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = grid,
        };
        organizerCard.Bind(Border.BackgroundProperty, organizerCard.GetResourceObservable("Surface"));
        organizerCard.Bind(Border.BorderBrushProperty, organizerCard.GetResourceObservable("Line"));
        AutomationProperties.SetName(organizerCard, "Organize projects");
        var dim = new Border { Opacity = 0.7 };
        dim.Bind(Border.BackgroundProperty, dim.GetResourceObservable("Deep"));
        organizerOverlay = new Panel { Name = "ProjectOrganizerOverlay", IsVisible = false, Children = { dim, organizerCard } };
        KeyboardNavigation.SetTabNavigation(organizerOverlay, KeyboardNavigationMode.Cycle);
        organizerOverlay.AddHandler(KeyDownEvent, OrganizerKeyDown, RoutingStrategies.Tunnel);
        ((Panel)MainSurface.Parent!).Children.Add(organizerOverlay);
        DataContextChanged += OrganizerContextChanged;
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
        var focusedTag = keepFocus ? (FocusManager?.GetFocusedElement() as Control)?.Tag as string : null;
        renderedStep = model.OrganizerStep;
        organizerButtons!.Children.Clear();
        organizerSummary = null;
        organizerContinue = null;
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
            if (focusedTag != null && Find(organizerCard!, focusedTag) is { } again && again.Focus(NavigationMethod.Tab)) return;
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
        var button = new Button { Content = text, Tag = tag, IsEnabled = enabled }.As(kind);
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => click();
        organizerButtons!.Children.Add(button);
        return button;
    }

    private static TextBlock OrganizerText(string text, bool muted = false)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        if (muted) block.Bind(TextBlock.ForegroundProperty, block.GetResourceObservable("Muted"));
        return block;
    }

    private static TextBlock OrganizerHeading(string text)
    {
        var block = new TextBlock { Text = text, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) };
        AutomationProperties.SetHeadingLevel(block, 2);
        return block;
    }

    // ---- scope ----

    private Control? RenderScope(WorkspaceViewModel model)
    {
        organizerHeading!.Text = "Organize projects";
        var scope = model.OrganizerScope;
        CheckBox Option(string label, string tag, bool value, Func<OrganizerScope, bool, OrganizerScope> set)
        {
            var box = new CheckBox { Content = label, IsChecked = value, Tag = tag };
            AutomationProperties.SetName(box, label);
            box.IsCheckedChanged += (_, _) => model.OrganizerScope = set(model.OrganizerScope, box.IsChecked == true);
            return box;
        }
        var matching = Option("Match chats to existing projects", "scope-existing", scope.MatchExisting, (s, v) => s with { MatchExisting = v });
        var panel = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                OrganizerText("Organize projects suggests where unfiled chats belong. Nothing changes until you review the suggestions and choose Apply."),
                OrganizerText(model.OrganizerCandidateCount == 1 ? "1 unfiled chat is in scope." : $"{model.OrganizerCandidateCount} unfiled chats are in scope."),
                OrganizerHeading("Suggestions"),
                matching,
                Option("Suggest new projects", "scope-new", scope.SuggestNew, (s, v) => s with { SuggestNew = v }),
                OrganizerHeading("What the model can see"),
                OrganizerText("Chat titles and folder names. Transcripts and files are never read.", muted: true),
                Option("Include archived chats", "scope-archived", scope.IncludeArchived, (s, v) => s with { IncludeArchived = v }),
                Option("Include saved recaps", "scope-recaps", scope.IncludeRecaps, (s, v) => s with { IncludeRecaps = v }),
                OrganizerText("These two choices apply to this run only.", muted: true),
            },
        };
        if (!scope.Valid) panel.Children.Add(OrganizerText("Choose at least one kind of suggestion."));
        organizerBody!.Content = panel;
        OrganizerButton("Cancel", ActionKind.Secondary, "organizer-cancel", CloseOrganizer);
        if (model.OrganizerReview != null)
            OrganizerButton("Back to review", ActionKind.Secondary, "organizer-resume", () => model.ResumeOrganizerReview());
        var analyze = OrganizerButton(model.OrganizerCanRetry ? "Try again" : "Analyze", ActionKind.Primary, "organizer-analyze",
            () => _ = model.AnalyzeProjectsAsync(), scope.Valid && model.OrganizerCandidateCount > 0 && model.CanUseProjectOrganizer);
        analyze.IsDefault = true;
        return analyze.IsEnabled ? analyze : matching;
    }

    private Control? RenderAnalyzing(WorkspaceViewModel model)
    {
        organizerHeading!.Text = "Analyzing…";
        var progress = new ProgressBar { IsIndeterminate = true, Height = 4 };
        AutomationProperties.SetName(progress, "Analyzing");
        organizerBody!.Content = new StackPanel
        {
            Spacing = 8,
            Children = { OrganizerText("Looking at chat titles and folder names. Nothing changes until you apply."), progress },
        };
        return OrganizerButton("Cancel analysis", ActionKind.Secondary, "organizer-cancel-analysis", model.CancelOrganizerAnalysis);
    }

    // ---- review ----

    private Control? RenderReview(WorkspaceViewModel model)
    {
        organizerHeading!.Text = "Review suggestions";
        if (model.OrganizerReview is not { } review) return null;
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(OrganizerText("Rename, merge, include or exclude groups, and move chats. Only Apply changes projects."));
        if (review.Truncated) panel.Children.Add(OrganizerText("Only part of your history was analyzed. Run again later for the rest.", muted: true));
        Control? first = null;
        var existing = review.ExistingGroups.ToArray();
        var created = review.NewGroups.ToArray();
        if (existing.Length != 0) panel.Children.Add(OrganizerHeading("Existing projects"));
        // Every group is drawn; only the first one's control is kept for initial focus.
        foreach (var group in existing)
        {
            var control = AddGroup(panel, model, review, group);
            first ??= control;
        }
        if (created.Length != 0) panel.Children.Add(OrganizerHeading("New projects"));
        foreach (var group in created)
        {
            var control = AddGroup(panel, model, review, group);
            first ??= control;
        }
        AddLoose(panel, model, review, "Needs review", "Chats the model could not place. They stay unfiled unless you move them.", review.NeedsReview);
        AddLoose(panel, model, review, "Left unfiled", "Chats you chose to leave out.", review.LeftUnfiled);
        organizerSummary = OrganizerText("");
        AutomationProperties.SetLiveSetting(organizerSummary, AutomationLiveSetting.Polite);
        panel.Children.Add(organizerSummary);
        organizerBody!.Content = panel;
        OrganizerButton("Back", ActionKind.Secondary, "organizer-back", () => model.OrganizerBack());
        OrganizerButton("Cancel", ActionKind.Secondary, "organizer-cancel", CloseOrganizer);
        organizerContinue = OrganizerButton("Continue", ActionKind.Primary, "organizer-continue", () => model.OrganizerContinue());
        UpdateReviewSummary(review);
        return first ?? organizerContinue;
    }

    private void UpdateReviewSummary(OrganizerReview review)
    {
        var summary = review.Summarize();
        organizerContinue!.IsEnabled = summary.CanApply;
        organizerSummary!.Text = summary.Problems.Count != 0 ? string.Join(" ", summary.Problems)
            : summary.ChatsToMove == 0 ? "No chats would move. Include a group or move a chat to continue."
            : $"{Chats(summary.ChatsToMove)} would move; {Chats(summary.LeftUnfiled)} would stay unfiled.";
    }

    private static string Chats(int n) => n == 1 ? "1 chat" : $"{n} chats";

    private Control AddGroup(StackPanel panel, WorkspaceViewModel model, OrganizerReview review, OrganizerGroup group)
    {
        var display = OrganizerReview.DisplayName(group);
        var include = new CheckBox { IsChecked = group.Included, Tag = $"include:{group.Key}" };
        AutomationProperties.SetName(include, $"Include {display}");
        include.IsCheckedChanged += (_, _) =>
        {
            review.SetIncluded(group.Key, include.IsChecked == true);
            model.OrganizerEdited();
        };
        Control name;
        if (group.Kind == OrganizerGroupKind.New)
        {
            var box = new TextBox { Text = group.Name, PlaceholderText = "Project name", MinWidth = 220, Tag = $"name:{group.Key}" };
            AutomationProperties.SetName(box, "New project name");
            box.TextChanged += (_, _) =>
            {
                review.Rename(group.Key, box.Text ?? "");
                organizerEditing = true;
                try { model.OrganizerEdited(); } finally { organizerEditing = false; }
                UpdateReviewSummary(review);
            };
            name = box;
        }
        else name = new TextBlock { Text = display, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold };
        var count = OrganizerText(group.Kind == OrganizerGroupKind.New ? $"new · {Chats(group.Chats.Count)}" : Chats(group.Chats.Count), muted: true);
        count.VerticalAlignment = VerticalAlignment.Center;
        var expand = new Button { Content = group.Expanded ? "Hide chats" : "Show chats", Tag = $"expand:{group.Key}" }.As(ActionKind.Secondary);
        AutomationProperties.SetName(expand, $"{(group.Expanded ? "Hide" : "Show")} chats in {display}");
        expand.Click += (_, _) =>
        {
            group.Expanded = !group.Expanded;
            model.OrganizerEdited();
        };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { include, name, count, expand } };
        var targets = review.Groups.Where(g => g.Key != group.Key).ToArray();
        if (targets.Length != 0)
        {
            var merge = new Button { Content = "Merge into…", Tag = $"merge:{group.Key}" }.As(ActionKind.Secondary);
            AutomationProperties.SetName(merge, $"Merge {display} into another project");
            // Labels are read when the menu opens, so a rename typed since the last redraw shows.
            Menu(merge, () => review.Groups.Where(t => t.Key != group.Key).Select(t =>
                (t.Kind == OrganizerGroupKind.New ? $"{OrganizerReview.DisplayName(t)} (new)" : t.Name,
                (Action)(() => { review.Merge(group.Key, t.Key); model.OrganizerEdited(); }))));
            header.Children.Add(merge);
        }
        panel.Children.Add(header);
        if (group.Expanded)
            foreach (var chat in group.Chats.ToArray()) panel.Children.Add(ChatRow(model, review, chat));
        return group.Kind == OrganizerGroupKind.New ? name : include;
    }

    private void AddLoose(StackPanel panel, WorkspaceViewModel model, OrganizerReview review, string title, string note, IReadOnlyList<string> chats)
    {
        if (chats.Count == 0) return;
        panel.Children.Add(OrganizerHeading($"{title} ({chats.Count})"));
        panel.Children.Add(OrganizerText(note, muted: true));
        foreach (var chat in chats.ToArray()) panel.Children.Add(ChatRow(model, review, chat));
    }

    private Control ChatRow(WorkspaceViewModel model, OrganizerReview review, string chatId)
    {
        var title = review.Title(chatId);
        var folder = review.Chat(chatId)?.Project is { Length: > 0 } dir ? Path.GetFileName(dir.TrimEnd('/', '\\')) : "";
        var move = new Button { Content = "Move…", Tag = $"move:{chatId}" }.As(ActionKind.Secondary);
        AutomationProperties.SetName(move, $"Move {title}");
        Menu(move, () => review.Destinations(chatId).Select(d => (d.Label,
            (Action)(() => { review.Move(chatId, d); model.OrganizerEdited(); }))));
        var label = OrganizerText(folder.Length == 0 ? title : $"{title} · {folder}");
        label.VerticalAlignment = VerticalAlignment.Center;
        var row = new DockPanel { Margin = new(24, 0, 0, 0), Children = { move, label } };
        DockPanel.SetDock(move, Dock.Right);
        return row;
    }

    // Attaches a menu to the button whose items are rebuilt from current review data each time it
    // opens (button activation or the platform context gesture). Nothing is redrawn, so focus stays put.
    private static void Menu(Button button, Func<IEnumerable<(string Label, Action Pick)>> items)
    {
        var menu = new ContextMenu();
        void Fill()
        {
            menu.Items.Clear();
            foreach (var (label, pick) in items())
            {
                var item = new MenuItem { Header = label };
                AutomationProperties.SetName(item, label);
                item.Click += (_, _) => pick();
                menu.Items.Add(item);
            }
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
        var panel = new StackPanel { Spacing = 6 };
        if (summary.ProjectsToCreate.Count != 0)
        {
            panel.Children.Add(OrganizerHeading($"Create {(summary.ProjectsToCreate.Count == 1 ? "1 project" : $"{summary.ProjectsToCreate.Count} projects")}"));
            foreach (var name in summary.ProjectsToCreate) panel.Children.Add(OrganizerText("• " + name));
        }
        panel.Children.Add(OrganizerHeading($"Move {Chats(summary.ChatsToMove)}"));
        foreach (var (name, chats, isNew) in summary.Destinations) panel.Children.Add(OrganizerText($"• {name}{(isNew ? " (new)" : "")}: {Chats(chats)}"));
        panel.Children.Add(OrganizerHeading("Not moved"));
        panel.Children.Add(OrganizerText($"Needs review: {Chats(summary.NeedsReview)}. Excluded: {Chats(summary.Excluded)}. " +
            $"In total {Chats(summary.LeftUnfiled)} stay unfiled."));
        panel.Children.Add(OrganizerText("Apply makes these changes as one step. The sidebar Undo button can reverse it.", muted: true));
        organizerBody!.Content = panel;
        OrganizerButton("Back", ActionKind.Secondary, "organizer-back", () => model.OrganizerBack(), !applying);
        OrganizerButton("Cancel", ActionKind.Secondary, "organizer-cancel", CloseOrganizer, !applying);
        var apply = OrganizerButton(model.OrganizerApplyPending ? "Try Apply again" : "Apply", ActionKind.Primary, "organizer-apply",
            () => _ = model.ApplyProjectOrganizerAsync(), !applying && summary.CanApply);
        return apply.IsEnabled ? apply : null;
    }
}
