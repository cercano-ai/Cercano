using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Path = Avalonia.Controls.Shapes.Path;

namespace Cercano.Desktop;

// The chat-model popover under the Main chip. A click on a choice saves it; there is no Apply step.
public partial class MainWindow
{
    private const string ModelNextTurnNote = "Applies from the next turn in this chat.";
    private const string CheckIcon = "M4 12.5L9.5 18L20 6.5";
    private const string AutomaticIcon = "M3 6H7L17 18H21 M3 18H7L17 6H21 M18 3L21 6L18 9 M18 15L21 18L18 21";

    private ModelPopoverSession? modelPopover;

    // One opening of the popover. Late results compare against it and are dropped.
    private sealed class ModelPopoverSession(IInputElement? returnFocus, bool keyboard)
    {
        public IInputElement? ReturnFocus { get; } = returnFocus;
        public bool Keyboard { get; } = keyboard;
        public CancellationTokenSource Dismissed { get; } = new();
        public TaskCompletionSource<SessionModelChoice?>? Choice { get; set; }
        public TaskCompletionSource<bool>? Retry { get; set; }
    }

    private void InitializeModelPopover()
    {
        // Seen before any other control and never handled: the same click still reaches its target.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (modelPopover != null && !InModelPopover(e.Source)) CloseModelPopover(restoreFocus: false);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(GotFocusEvent, (_, e) =>
        {
            if (modelPopover != null && !InModelPopover(e.Source)) CloseModelPopover(restoreFocus: false);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyDownEvent, ModelPopoverKeyDown, RoutingStrategies.Tunnel);
        ModelRetry.Click += (_, _) => modelPopover?.Retry?.TrySetResult(true);
        Deactivated += (_, _) => CloseModelPopover(restoreFocus: true);
        Closed += (_, _) => CloseModelPopover(restoreFocus: false);
    }

    private bool InModelPopover(object? source) => source is Visual visual &&
        (ModelPopoverCard == visual || ModelPopoverCard.IsVisualAncestorOf(visual) ||
         ChatModelButton == visual || ChatModelButton.IsVisualAncestorOf(visual));

    private void PickSessionModel(object? sender, RoutedEventArgs args)
    {
        if (modelPopover != null) CloseModelPopover(restoreFocus: true);
        else ShowModelPopover(DataContext as WorkspaceViewModel, ((IPseudoClasses)ChatModelButton.Classes).Contains(":focus-visible"));
    }

    private void OpenSessionModel(WorkspaceViewModel? model) => ShowModelPopover(model, keyboard: true);

    private async void ShowModelPopover(WorkspaceViewModel? model, bool keyboard)
    {
        if (modelPopover != null || model is not { CanPickSessionModel: true }) return;
        var view = modelPopover = new(FocusManager?.GetFocusedElement(), keyboard);
        // The chip disappears with its chat, so its popover must too. Posted: this runs inside the change.
        void Watch(object? _, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(WorkspaceViewModel.ShowSessionModel) && !model.ShowSessionModel)
                Dispatcher.UIThread.Post(() => { if (modelPopover == view) CloseModelPopover(restoreFocus: true); });
        }
        model.PropertyChanged += Watch;
        try
        {
            ShowModelMessage("Reading this chat’s model…");
            ModelPopover.IsOpen = true;
            while (modelPopover == view)
            {
                ModelPopoverCard.Focus();
                var outcome = await model.PickSessionModelAsync((offer, token) => ChooseModelAsync(view, offer, token), view.Dismissed.Token);
                if (modelPopover != view) return;
                if (outcome.Error is not { } error)
                {
                    CloseModelPopover(restoreFocus: true);
                    return;
                }
                ShowModelMessage(error, failed: true);
                ModelRetry.Focus(FocusBy(view));
                view.Retry = new();
                if (!await view.Retry.Task) return;
                ShowModelMessage("Reading this chat’s model…");
            }
        }
        finally { model.PropertyChanged -= Watch; }
    }

    private void CloseModelPopover(bool restoreFocus)
    {
        if (modelPopover is not { } view) return;
        modelPopover = null;
        ModelPopover.IsOpen = false;
        if (restoreFocus)
            (view.ReturnFocus is Control { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } ? view.ReturnFocus : ChatModelButton).Focus();
        view.Dismissed.Cancel();
        view.Choice?.TrySetResult(null);
        view.Retry?.TrySetResult(false);
    }

    private static NavigationMethod FocusBy(ModelPopoverSession view) =>
        view.Keyboard ? NavigationMethod.Tab : NavigationMethod.Unspecified;

    private void ModelPopoverKeyDown(object? sender, KeyEventArgs e)
    {
        if (modelPopover == null || e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key == Key.Escape)
        {
            CloseModelPopover(restoreFocus: true);
            e.Handled = true;
            return;
        }
        var rows = ModelChoices.Children.OfType<Button>().Where(b => b.IsEffectivelyEnabled).ToList();
        if (rows.Count == 0 || e.Key is not (Key.Up or Key.Down or Key.Home or Key.End)) return;
        var at = rows.FindIndex(b => b.IsFocused);
        var next = e.Key switch
        {
            Key.Home => 0,
            Key.End => rows.Count - 1,
            Key.Down => (at + 1) % rows.Count,
            _ => at <= 0 ? rows.Count - 1 : at - 1
        };
        rows[next].Focus(NavigationMethod.Directional);
        e.Handled = true;
    }

    private void ShowModelMessage(string? message, bool failed = false)
    {
        if (message != null) ModelChoices.Children.Clear();
        ModelChoices.IsVisible = ModelChoices.Children.Count != 0;
        ModelPopoverStatus.Text = message;
        ModelPopoverStatus.IsVisible = message != null;
        ModelPopoverStatus.Margin = new Thickness(16, 12);
        Themed(ModelPopoverStatus, TextBlock.ForegroundProperty, failed ? "Error" : "Muted");
        ModelRetry.IsVisible = failed;
        ModelPopoverNote.Text = ModelNextTurnNote;
    }

    private async Task<SessionModelChoice?> ChooseModelAsync(ModelPopoverSession view, SessionModelOffer offer, CancellationToken token)
    {
        if (modelPopover != view || token.IsCancellationRequested) return null;
        var picked = view.Choice = new();
        using var cancel = token.Register(() => Dispatcher.UIThread.Post(() => picked.TrySetResult(null)));

        var status = offer.Status;
        var tiers = offer.Choices.Where(c => c.Tier != null)
            .Select(c => (Choice: c, status.Tiers!.First(t => t?.Tier == c.Tier)!.Model)).ToList();
        // The agent saves a profile and model, not a tier. Name a tier only when exactly one matches.
        var matches = status.Override is { } saved && saved.Profile == status.Effective?.Profile
            ? tiers.Where(t => t.Model == saved.Model).ToList() : [];
        var current = matches.Count == 1 ? matches[0].Choice : null;

        ModelChoices.Children.Clear();
        Add("Automatic", "Default routing", AutomaticGlyph(), offer.Choices.FirstOrDefault(c => c.Tier == null), status.Override == null);
        foreach (var (choice, model) in tiers)
            Add(char.ToUpperInvariant(choice.Tier![0]) + choice.Tier[1..], model, TierGlyph(choice.Tier), choice, choice == current);
        if (status.Override is { } route && current == null)
            Add("Current choice", $"{route.Profile} / {route.Model}", TierGlyph(""), null, true);
        ShowModelMessage(null);
        if (!offer.SupportsOwnedChange)
            ModelPopoverNote.Text = "Read only: this agent does not support changing the model from this window.";
        else if (tiers.Count == 0)
            ModelPopoverNote.Text = "The agent reported no other choices for this chat.";

        var rows = ModelChoices.Children.OfType<Button>().ToList();
        for (var i = 0; i < rows.Count; i++)
        {
            AutomationProperties.SetPositionInSet(rows[i], i + 1);
            AutomationProperties.SetSizeOfSet(rows[i], rows.Count);
        }
        ModelPopoverCard.UpdateLayout();
        rows.First(r => r.Classes.Contains("selected")).Focus(FocusBy(view));
        return await picked.Task;

        void Add(string label, string detail, Control glyph, SessionModelChoice? choice, bool selected)
        {
            var row = ModelRow(label, detail, glyph, selected);
            row.IsEnabled = offer.SupportsOwnedChange;
            row.Click += (_, _) =>
            {
                if (modelPopover != view || picked.Task.IsCompleted) return;
                if (selected || choice == null)
                {
                    CloseModelPopover(restoreFocus: true); // Already in effect: nothing to save.
                    return;
                }
                ModelPopoverNote.Text = "Saving…";
                picked.TrySetResult(choice);
            };
            ModelChoices.Children.Add(row);
        }
    }

    private static Button ModelRow(string label, string detail, Control glyph, bool selected)
    {
        var name = new TextBlock { Text = label, FontSize = 13, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var exact = new TextBlock { Text = detail, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        Themed(name, TextBlock.ForegroundProperty, "Strong");
        Themed(exact, TextBlock.ForegroundProperty, "Muted");
        var text = new StackPanel { Spacing = 2, Margin = new Thickness(0, 7), VerticalAlignment = VerticalAlignment.Center, Children = { name, exact } };
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(text, 1);
        var content = new Grid { ColumnDefinitions = new("44,*,36") };
        if (selected)
        {
            var tint = new Border { Opacity = 0.16, CornerRadius = new CornerRadius(5) };
            Themed(tint, Border.BackgroundProperty, "Orange");
            Grid.SetColumnSpan(tint, 3);
            var check = Glyph(CheckIcon, "Orange", 13);
            check.HorizontalAlignment = HorizontalAlignment.Center;
            check.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(check, 2);
            content.Children.Add(tint);
            content.Children.Add(check);
        }
        content.Children.Add(glyph);
        content.Children.Add(text);
        var row = new Button { Content = content };
        row.Classes.Add("model-choice");
        row.Classes.Set("selected", selected);
        AutomationProperties.SetName(row, $"{label}, {detail}{(selected ? ", selected" : "")}");
        ToolTip.SetTip(row, detail); // A long model name is trimmed in the row.
        return row;
    }

    private static Control AutomaticGlyph() => Glyph(AutomaticIcon, "Cyan", 17);

    // Bars show the tier the agent named. An unfamiliar tier gets no implied rank.
    private static Control TierGlyph(string tier)
    {
        var (filled, color) = tier switch
        {
            "premium" => (3, "Orange"),
            "standard" => (2, "Cyan"),
            "economy" => (1, "Lime"),
            _ => (0, "Muted")
        };
        var bars = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1.5 };
        for (var i = 0; i < 3; i++)
        {
            var bar = new Rectangle { Width = 4.5, Height = 4 * (i + 1), RadiusX = 1, RadiusY = 1, VerticalAlignment = VerticalAlignment.Bottom };
            Themed(bar, Shape.FillProperty, filled == 0 ? color : i < filled ? color : "Line");
            bars.Children.Add(bar);
        }
        return bars;
    }

    private static Path Glyph(string data, string color, double size)
    {
        var path = new Path
        {
            Data = Geometry.Parse(data), Width = size, Height = size, Stretch = Stretch.Uniform,
            StrokeThickness = 1.6, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round
        };
        Themed(path, Shape.StrokeProperty, color);
        return path;
    }

    private static void Themed(Control control, AvaloniaProperty property, string key) =>
        control[!property] = new DynamicResourceExtension(key);
}
