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
        // Set while choices are shown: (all models, move focus) and the search filter.
        public Action<bool, bool>? ShowTab { get; set; }
        public Action? Filter { get; set; }
        public TextBlock NoMatch { get; } = ModelGroup.Note();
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
        ModelTiersTab.Click += (_, _) => modelPopover?.ShowTab?.Invoke(false, false);
        ModelAllTab.Click += (_, _) => modelPopover?.ShowTab?.Invoke(true, true);
        ModelSearch.TextChanged += (_, _) => modelPopover?.Filter?.Invoke();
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
        if (e.Key is (Key.Left or Key.Right) && (ModelTiersTab.IsFocused || ModelAllTab.IsFocused))
        {
            var all = e.Key == Key.Right;
            modelPopover.ShowTab?.Invoke(all, false);
            (all ? ModelAllTab : ModelTiersTab).Focus(NavigationMethod.Directional);
            e.Handled = true;
            return;
        }
        // Home and End move the caret while searching.
        if (ModelSearch.IsKeyboardFocusWithin && e.Key is (Key.Home or Key.End)) return;
        var rows = ModelRows();
        if (rows.Count == 0 || e.Key is not (Key.Up or Key.Down or Key.Home or Key.End)) return;
        var at = rows.FindIndex(b => b.IsFocused);
        if (e.Key == Key.Up && at == 0 && ModelSearch.IsVisible)
        {
            ModelSearch.Focus(NavigationMethod.Directional);
            e.Handled = true;
            return;
        }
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
        ModelTabs.IsVisible = message == null;
        ModelSearch.IsVisible = false;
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
        // Unfinished model lists stop when a choice is made or the popover closes.
        using var lists = CancellationTokenSource.CreateLinkedTokenSource(token);
        List<ModelGroup>? groups = null;
        var status = offer.Status;
        var follows = status.ConfiguredTiers != null;

        view.ShowTab = ShowTab;
        view.Filter = Filter;
        ModelSearch.Text = "";
        ShowModelMessage(null);
        // An exact pin is not one of the tiers, so open where it is listed.
        ShowTab(follows && status.Override is { } exact && string.IsNullOrEmpty(exact.Tier), true);
        try { return await picked.Task; }
        finally
        {
            view.ShowTab = null;
            view.Filter = null;
            lists.Cancel();
        }

        void ShowTab(bool all, bool focus)
        {
            if (picked.Task.IsCompleted) return;
            foreach (var (tab, active, name) in new[] { (ModelTiersTab, !all, "Tiers"), (ModelAllTab, all, "All models") })
            {
                tab.Classes.Set("active", active);
                AutomationProperties.SetName(tab, active ? name + ", selected" : name);
            }
            ModelSearch.IsVisible = all;
            ModelChoices.Children.Clear();
            ModelChoices.IsVisible = true;
            ModelScroll.Offset = default;
            if (all) ShowAll();
            else ShowTiers();
            if (!offer.SupportsOwnedChange)
                ModelPopoverNote.Text = "Read only: this agent does not support changing the model from this window.";
            ModelPopoverCard.UpdateLayout();
            if (!focus) return;
            if (all) ModelSearch.Focus(FocusBy(view));
            else (ModelRows().FirstOrDefault(r => r.Classes.Contains("selected")) ?? ModelRows().FirstOrDefault())?.Focus(FocusBy(view));
        }

        void ShowTiers()
        {
            var tiers = offer.Choices.Where(c => c.Tier != null).Select(c => (Choice: c, Detail: TierDetail(c.Tier!))).ToList();
            SessionModelChoice? current;
            if (follows) current = tiers.FirstOrDefault(t => t.Choice.Tier == status.Override?.Tier).Choice;
            else
            {
                // An older agent saves a profile and model, not a tier. Name a tier only when exactly one matches.
                var matches = status.Override is { } saved && saved.Profile == status.Effective?.Profile
                    ? tiers.Where(t => t.Detail == saved.Model).ToList() : [];
                current = matches.Count == 1 ? matches[0].Choice : null;
            }

            Add("Automatic", status.Default is { } normal && normal.Model.Length != 0
                    ? $"Default • {status.AccountLabel(normal.Profile)} / {normal.Model}" : "Default routing",
                AutomaticGlyph(), offer.Choices.FirstOrDefault(c => c.Tier == null), status.Override == null);
            foreach (var (choice, detail) in tiers)
                Add(TierName(choice.Tier!), detail, TierGlyph(choice.Tier!), choice, choice == current);
            if (status.Override is { } route && current == null)
            {
                if (!follows) Add("Current choice", $"{status.AccountName(route.Profile)} / {route.Model}", TierGlyph(""), null, true);
                else if (!string.IsNullOrEmpty(route.Tier))
                    Add(TierName(route.Tier), "Not configured in the tier settings", TierGlyph(route.Tier), null, true);
            }
            ModelPopoverNote.Text = tiers.Count == 0
                ? follows ? "No cloud tiers are configured for Main." : "The agent reported no other choices for this chat."
                : follows ? "Uses the tier settings from your next turn." : ModelNextTurnNote;
            var rows = ModelChoices.Children.OfType<Button>().ToList();
            for (var i = 0; i < rows.Count; i++)
            {
                AutomationProperties.SetPositionInSet(rows[i], i + 1);
                AutomationProperties.SetSizeOfSet(rows[i], rows.Count);
            }
        }

        string TierDetail(string tier)
        {
            if (!follows) return status.Tiers!.First(t => t?.Tier == tier)!.Model;
            var route = status.ConfiguredTiers!.First(t => t.Tier == tier);
            return $"{status.AccountLabel(route.Profile)} / {route.Model}";
        }

        void Add(string label, string detail, Control glyph, SessionModelChoice? choice, bool selected) =>
            ModelChoices.Children.Add(Choosable(ModelRow(label, detail, glyph, selected), choice, selected));

        Button Choosable(Button row, SessionModelChoice? choice, bool selected)
        {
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
            return row;
        }

        void ShowAll()
        {
            ModelPopoverNote.Text = "Pins this model from the next turn.";
            if (groups == null)
            {
                // Lists are read only once this tab is opened, and kept until the popover closes.
                groups = (status.Accounts ?? []).DistinctBy(a => a.Name)
                    .Select(a => new ModelGroup(a.Name, status.AccountLabel(a.Name)))
                    .OrderBy(g => g.Label, StringComparer.OrdinalIgnoreCase).ToList();
                foreach (var group in groups) Load(group);
            }
            foreach (var group in groups) ModelChoices.Children.Add(group.Panel);
            ModelChoices.Children.Add(view.NoMatch);
            Filter();
        }

        async void Load(ModelGroup group)
        {
            group.Show(null);
            CloudModelCatalogResult result;
            try { result = await offer.ModelsAsync(group.Account, lists.Token); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (ex is InvalidOperationException or Grpc.Core.RpcException or System.IO.IOException)
            {
                result = CloudModelCatalogResult.Unavailable;
            }
            if (modelPopover != view || picked.Task.IsCompleted) return;
            if (group.Panel.IsKeyboardFocusWithin) ModelSearch.Focus(); // Its rows are about to be replaced.
            group.Show(result);
            var pinned = status.Override is { } o && string.IsNullOrEmpty(o.Tier) && o.Profile == group.Account ? o.Model : null;
            // Leave out only what the account's own list says cannot run a chat with tools.
            var models = result.Models.Where(m => m.Id == pinned || !m.Deprecated &&
                    m.Chat != CloudModelCapability.Unsupported && m.Tools != CloudModelCapability.Unsupported)
                .DistinctBy(m => m.Id)
                .Select(m => (m.Id, Name: string.IsNullOrWhiteSpace(m.DisplayName) ? m.Id : m.DisplayName)).ToList();
            // The saved pin stays visible even if the list lacks it or could not be read.
            if (pinned != null && models.All(m => m.Id != pinned)) models.Insert(0, (pinned, pinned));
            var repeated = models.GroupBy(m => m.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            foreach (var (id, name) in models)
            {
                var row = ExactModelRow(repeated.Contains(name) ? $"{name} ({id})" : name, id, group.Label, id == pinned);
                group.Add(Choosable(row, SessionModelOffer.Pin(group.Account, id), id == pinned), $"{group.Label} {group.Account} {name} {id}");
            }
            if (result.Failed)
            {
                group.Retry.Click += (_, _) =>
                {
                    ModelSearch.Focus();
                    Load(group);
                    Filter();
                };
                group.Panel.Children.Add(group.Retry);
            }
            else if (models.Count == 0) group.Say("This account lists no chat models.");
            Filter();
        }

        void Filter()
        {
            if (groups == null) return;
            var words = (ModelSearch.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var any = false;
            foreach (var group in groups) any |= group.Filter(words);
            view.NoMatch.IsVisible = !any;
            view.NoMatch.Text = groups.Count == 0 ? "No cloud accounts are configured."
                : groups.Any(g => g.Loading) ? "Loading models…"
                : groups.Any(g => g.Failed) ? "No matching models. Some accounts could not be read." : "No matching models.";
        }
    }

    // Choices that can take focus now, in display order. Excludes "Check again".
    private List<Button> ModelRows() => ModelChoices.GetVisualDescendants().OfType<Button>()
        .Where(b => b.Classes.Contains("model-choice") && b.IsEffectivelyEnabled && b.IsEffectivelyVisible).ToList();

    private static string TierName(string tier) => char.ToUpperInvariant(tier[0]) + tier[1..];

    // One configured account and the models it reported.
    private sealed class ModelGroup
    {
        private readonly TextBlock header;
        private readonly TextBlock message = Note();
        private readonly List<(Button Row, string Text)> rows = [];

        public ModelGroup(string account, string label)
        {
            (Account, Label) = (account, label);
            header = new() { Text = label, FontSize = 12, FontWeight = FontWeight.SemiBold, Margin = new Thickness(16, 6, 16, 2) };
            Themed(header, TextBlock.ForegroundProperty, "Cyan");
        }

        public string Account { get; }
        public string Label { get; }
        public StackPanel Panel { get; } = new() { Spacing = 2 };
        public Button Retry { get; private set; } = new();
        public bool Loading { get; private set; }
        public bool Failed { get; private set; }

        public static TextBlock Note()
        {
            var note = new TextBlock { FontSize = 12, Margin = new Thickness(36, 4, 16, 6), TextWrapping = TextWrapping.Wrap };
            Themed(note, TextBlock.ForegroundProperty, "Muted");
            return note;
        }

        /// Null shows that the list is being read.
        public void Show(CloudModelCatalogResult? result)
        {
            Loading = result == null;
            Failed = result?.Failed == true;
            rows.Clear();
            Panel.Children.Clear();
            Panel.Children.Add(header);
            Panel.Children.Add(message);
            message.IsVisible = false;
            if (Loading) Say("Loading models…");
            if (!Failed) return;
            Say("Could not read this account’s models.");
            Retry = new Button { Content = "Check again", FontSize = 12, Margin = new Thickness(36, 0, 0, 6) }.As(ActionKind.Secondary);
            AutomationProperties.SetName(Retry, $"Check {Label} models again");
        }

        public void Say(string text) => (message.Text, message.IsVisible) = (text, true);

        public void Add(Button row, string text)
        {
            rows.Add((row, text));
            Panel.Children.Add(row);
        }

        public bool Filter(string[] words)
        {
            bool Has(string text) => words.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
            var shown = message.IsVisible && Has($"{Label} {Account}");
            foreach (var (row, text) in rows) shown |= row.IsVisible = Has(text);
            return Panel.IsVisible = shown;
        }
    }

    private static Button ExactModelRow(string name, string id, string account, bool selected)
    {
        var text = new TextBlock { Text = name, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        Themed(text, TextBlock.ForegroundProperty, "Strong");
        Grid.SetColumn(text, 1);
        var row = SelectableRow(new Grid { ColumnDefinitions = new("36,*,36"), Children = { text } }, selected);
        row.MinHeight = 36;
        AutomationProperties.SetName(row, $"{name}, {account}{(selected ? ", selected" : "")}");
        ToolTip.SetTip(row, id); // The exact id that is saved.
        return row;
    }

    private static Button SelectableRow(Grid content, bool selected)
    {
        if (selected)
        {
            var tint = new Border { Opacity = 0.16, CornerRadius = new CornerRadius(5) };
            Themed(tint, Border.BackgroundProperty, "Orange");
            Grid.SetColumnSpan(tint, 3);
            var check = Glyph(CheckIcon, "Orange", 13);
            check.HorizontalAlignment = HorizontalAlignment.Center;
            check.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(check, 2);
            content.Children.Insert(0, tint);
            content.Children.Add(check);
        }
        var row = new Button { Content = content };
        row.Classes.Add("model-choice");
        row.Classes.Set("selected", selected);
        return row;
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
        var row = SelectableRow(new Grid { ColumnDefinitions = new("44,*,36"), Children = { glyph, text } }, selected);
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
