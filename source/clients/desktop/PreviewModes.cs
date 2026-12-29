using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Cercano.Desktop;

/// The preview's two larger modes. The overlay shows a second surface above the
/// untouched split workspace. The expanded workspace only re-places the live
/// preview and chat panes: they keep their controls, draft, owner and approvals.
public partial class MainWindow
{
    private const double ChatMargin = 18, PreviewBar = 52, ClickSlop = 4;
    private static readonly Size CompactChat = new(242, 48);
    // Room for the title, the four zoom tools and Close around even a tiny image.
    private static readonly Size OverlayImageCard = new(320, 180);

    private Action applyPaneLayout = () => { };
    private bool previewExpanded, expandedChatOpen, expandedChatLeft;
    private (DocumentPreview Document, Vector Offset)? splitPosition;
    private (SavedBlock Image, (bool Fit, double Scale, Vector Offset) View)? splitImage;

    private WorkspaceViewModel? previewModel;
    private bool previewCheckQueued;
    private string? overlayChat;
    private IInputElement? overlayReturnFocus;

    private sealed record PreviewPress(IPointer Pointer, Point Position, bool OnText, IInputElement? Focus);
    private PreviewPress? previewPress;
    private DispatcherTimer? previewClick;

    internal bool PreviewExpanded => previewExpanded;

    // Registered before Help: Avalonia runs the newest tunnel handler first, and Help is the top layer.
    private void InitializePreviewModes()
    {
        AddHandler(KeyDownEvent, PreviewOverlayKeyDown, RoutingStrategies.Tunnel);
        PreviewPane.AddHandler(PointerPressedEvent, PreviewPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        PreviewPane.AddHandler(PointerReleasedEvent, PreviewReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        PreviewPane.AddHandler(KeyDownEvent, PreviewBodyKeyDown);
        PreviewPane.SizeChanged += (_, _) => PlaceExpandedChat();

        PreviewExpand.Click += (_, _) => { if (previewExpanded) CollapsePreview(); else ExpandPreview(); };
        PreviewOverlayClose.Click += (_, _) => ClosePreviewOverlay();
        PreviewBackdrop.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            // The second half of a double-click that opened the overlay must not close it.
            if (e.ClickCount == 1) ClosePreviewOverlay();
        };
        OverlayFit.Click += (_, _) => OverlayImage.Zoom(false);
        OverlayActualSize.Click += (_, _) => OverlayImage.Zoom(true);
        OverlayZoomOut.Click += (_, _) => OverlayImage.Scale(.8);
        OverlayZoomIn.Click += (_, _) => OverlayImage.Scale(1.25);

        // Post: the press that focused the pill must finish before the pill is hidden.
        ChatPill.GotFocus += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (ChatPill.IsFocused) OpenExpandedChat(focus: true);
        });
        ChatPill.Click += (_, _) => OpenExpandedChat(focus: true);
        ChatMinimize.Click += (_, _) => MinimizeExpandedChat();
        ChatMove.Click += (_, _) =>
        {
            expandedChatLeft = !expandedChatLeft;
            PlaceExpandedChat();
        };

        DataContextChanged += (_, _) => WatchPreviewModel(DataContext as WorkspaceViewModel);
        Closed += (_, _) =>
        {
            CancelPreviewClick();
            WatchPreviewModel(null);
        };
        UpdateExpandButton();
    }

    // Bubble, after Settings: menus, Find and Settings get Escape first.
    private void InitializePreviewEscape() => KeyDown += (_, e) =>
    {
        if (e.Handled || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None ||
            !previewExpanded || !WorkspaceGrid.IsVisible || HelpOverlay.IsVisible) return;
        if (expandedChatOpen) MinimizeExpandedChat();
        else CollapsePreview();
        e.Handled = true;
    };

    private void WatchPreviewModel(WorkspaceViewModel? model)
    {
        if (ReferenceEquals(previewModel, model)) return;
        if (previewModel != null) previewModel.PropertyChanged -= PreviewModelChanged;
        ClosePreviewOverlay();
        CollapsePreview();
        previewModel = model;
        if (model != null) model.PropertyChanged += PreviewModelChanged;
        UpdateExpandButton();
    }

    private void PreviewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkspaceViewModel.CurrentPrompt)) PlaceExpandedChat();
        if (previewCheckQueued || e.PropertyName is not (null or "" or nameof(WorkspaceViewModel.Selected)
                or nameof(WorkspaceViewModel.PreviewTabs) or nameof(WorkspaceViewModel.PreviewImage)
                or nameof(WorkspaceViewModel.PreviewDocument) or nameof(WorkspaceViewModel.ShowingImagePreview))) return;
        // One tab switch publishes several properties; look only at the settled state.
        previewCheckQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            previewCheckQueued = false;
            UpdateExpandButton();
            if (previewExpanded && previewModel is not { PreviewTabs.Count: > 0 }) CollapsePreview();
            if (!PreviewOverlay.IsVisible) return;
            if (previewModel?.Selected?.Id != overlayChat || !HasOverlayContent) ClosePreviewOverlay();
            else ShowOverlayContent();
        });
    }

    private void UpdateExpandButton()
    {
        PreviewExpand.IsEnabled = previewExpanded || previewModel is { PreviewTabs.Count: > 0 };
        ExpandIcon.IsVisible = !previewExpanded;
        CollapseIcon.IsVisible = previewExpanded;
        var name = previewExpanded ? "Return to split view" : "Expand preview";
        AutomationProperties.SetName(PreviewExpand, name);
        ToolTip.SetTip(PreviewExpand, previewExpanded ? name + " (Escape)" : name);
    }

    // ---- Overlay ----

    private bool HasOverlayContent => previewModel is { } model &&
        (model.PreviewDocument != null || model is { ShowingImagePreview: true, PreviewImage: not null });

    private void OpenPreviewOverlay(IInputElement? returnFocus)
    {
        CancelPreviewClick();
        if (PreviewOverlay.IsVisible || previewExpanded || HelpOverlay.IsVisible || !WorkspaceGrid.IsVisible ||
            !HasOverlayContent) return;
        overlayChat = previewModel!.Selected?.Id;
        overlayReturnFocus = returnFocus;
        var place = DocumentPreview.Place;
        ShowOverlayContent();
        PreviewOverlay.IsVisible = true;
        if (place is { } start) OverlayDocument.GoTo(start);
        PreviewOverlayClose.Focus();
        MainSurface.IsEnabled = false;
    }

    private void ShowOverlayContent()
    {
        var model = previewModel!;
        OverlayDocument.Document = model.PreviewDocument;
        OverlayImage.Block = model.PreviewDocument == null ? model.PreviewImage : null;
        OverlayDocument.IsVisible = model.PreviewDocument != null;
        var image = model.PreviewDocument == null;
        OverlayImage.IsVisible = OverlayTools.IsVisible = image;
        // An image card is sized to the displayed image within the same margins; documents keep the full card.
        PreviewOverlayCard.HorizontalAlignment = image ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        PreviewOverlayCard.VerticalAlignment = image ? VerticalAlignment.Center : VerticalAlignment.Stretch;
        PreviewOverlayCard.MinWidth = image ? OverlayImageCard.Width : 0;
        PreviewOverlayCard.MinHeight = image ? OverlayImageCard.Height : 0;
        PreviewOverlayTitle.Text = model.PreviewTabs.FirstOrDefault(t => t.Active)?.Name;
    }

    private void ClosePreviewOverlay()
    {
        if (!PreviewOverlay.IsVisible) return;
        MainSurface.IsEnabled = true;
        PreviewOverlay.IsVisible = false;
        // Release the second decoded bitmap and rendered document.
        OverlayImage.Block = null;
        OverlayDocument.Document = null;
        if (overlayReturnFocus is not Control { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } control || !control.Focus())
            PreviewExpand.Focus();
        overlayReturnFocus = null;
        overlayChat = null;
    }

    private void PreviewOverlayKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || !PreviewOverlay.IsVisible) return;
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None) ClosePreviewOverlay();
        else if (!DesktopShortcuts.Find.Matches(e) && !DesktopShortcuts.Settings.Matches(e)) return;
        e.Handled = true;
    }

    private void PreviewPressed(object? sender, PointerPressedEventArgs e)
    {
        CancelPreviewClick();
        if (previewExpanded)
        {
            // The mode button keeps its own meaning; everything else is preview interaction.
            if (e.Source is not Visual pressed || !(pressed == PreviewExpand || PreviewExpand.IsVisualAncestorOf(pressed)))
                MinimizeExpandedChat();
            return;
        }
        if (e.ClickCount != 1 || e.KeyModifiers != KeyModifiers.None || e.Source is not Visual source ||
            e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        var document = source == DocumentPreview || DocumentPreview.IsVisualAncestorOf(source);
        if (!document && !(source is Image && PreviewSurface.IsVisualAncestorOf(source))) return;
        if (source.GetSelfAndVisualAncestors().TakeWhile(v => v != PreviewPane).Any(v => v is Button or ScrollBar)) return;
        // A click that only clears a selection stays in the document.
        if (document && DocumentPreview.HasSelection) return;
        previewPress = new(e.Pointer, e.GetPosition(this),
            source.GetSelfAndVisualAncestors().TakeWhile(v => v != PreviewPane).Any(v => v is SelectableTextBlock),
            FocusManager?.GetFocusedElement());
    }

    private void PreviewReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (previewPress is not { } press || press.Pointer != e.Pointer) return;
        previewPress = null;
        var moved = e.GetPosition(this) - press.Position;
        if (Math.Abs(moved.X) >= ClickSlop || Math.Abs(moved.Y) >= ClickSlop ||
            e.InitialPressMouseButton != MouseButton.Left) return;
        // On text, leave time for a double-click to select a word instead.
        var shown = previewModel?.PreviewDocument;
        previewClick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(press.OnText ? 300 : 1) };
        previewClick.Tick += (_, _) =>
        {
            CancelPreviewClick();
            if (ReferenceEquals(shown, previewModel?.PreviewDocument) && !DocumentPreview.HasSelection)
                OpenPreviewOverlay(press.Focus);
        };
        previewClick.Start();
    }

    private void CancelPreviewClick()
    {
        previewClick?.Stop();
        previewClick = null;
        previewPress = null;
    }

    private void PreviewBodyKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space) || e.KeyModifiers != KeyModifiers.None || previewExpanded ||
            !(ReferenceEquals(e.Source, PreviewSurface) || ReferenceEquals(e.Source, DocumentPreview))) return;
        OpenPreviewOverlay(e.Source as IInputElement);
        e.Handled = true;
    }

    // ---- Expanded workspace ----

    private void ExpandPreview()
    {
        CancelPreviewClick();
        if (previewExpanded || previewModel is not { PreviewTabs.Count: > 0 }) return;
        var place = DocumentPreview.Place;
        splitPosition = previewModel.PreviewDocument is { } document ? (document, document.Offset) : null;
        splitImage = previewModel is { ShowingImagePreview: true, PreviewImage: { } image } ? (image, PreviewSurface.View) : null;
        previewExpanded = true;
        expandedChatOpen = false;
        applyPaneLayout();
        PlaceExpandedChat();
        if (place is { } top) DocumentPreview.GoTo(top);
        UpdateExpandButton();
        PreviewExpand.Focus();
    }

    private void CollapsePreview()
    {
        if (!previewExpanded) return;
        // The compact chat is about to disappear with the mode.
        if (ChatPill.IsFocused || ChatMinimize.IsFocused || ChatMove.IsFocused) PreviewExpand.Focus();
        previewExpanded = expandedChatOpen = false;
        applyPaneLayout();
        PlaceExpandedChat();
        if (splitPosition is { } saved && ReferenceEquals(saved.Document, previewModel?.PreviewDocument))
            DocumentPreview.GoTo(saved.Offset);
        // Only undo the layout change, not a zoom chosen while expanded.
        if (splitImage is { } old && ReferenceEquals(old.Image, previewModel?.PreviewImage) &&
            (old.View.Fit, old.View.Scale) == (PreviewSurface.View.Fit, PreviewSurface.View.Scale))
            PreviewSurface.RestoreOffset(old.View.Offset);
        splitPosition = null;
        splitImage = null;
        UpdateExpandButton();
    }

    private void OpenExpandedChat(bool focus)
    {
        if (!previewExpanded) return;
        expandedChatOpen = true;
        PlaceExpandedChat();
        UpdateLayout();
        if (!focus) return;
        Composer.FocusDraftForSidebarSwitch();
        // Read-only chats have no composer. Never put focus on an approval action.
        if (!ChatContent.IsKeyboardFocusWithin) ChatMinimize.Focus();
    }

    private void MinimizeExpandedChat()
    {
        if (!previewExpanded || !expandedChatOpen) return;
        // Focusing the pill would reopen the chat.
        if (ChatPane.IsKeyboardFocusWithin) PreviewExpand.Focus();
        expandedChatOpen = false;
        PlaceExpandedChat();
    }

    private void PlaceExpandedChat()
    {
        var floating = previewExpanded;
        ChatPane.Classes.Set("floating", floating);
        ChatContent.IsVisible = !floating || expandedChatOpen;
        ChatPill.IsVisible = floating && !expandedChatOpen;
        ChatMove.IsVisible = ChatMinimize.IsVisible = floating;
        Grid.SetColumnSpan(ChatPane, floating ? 3 : 1);
        ChatPane.ZIndex = floating ? 1 : 0;

        // Keep the end of the preview clear of the compact chat.
        var clearance = floating ? CompactChat.Height + ChatMargin : 0;
        PreviewImageArea.Padding = new Thickness(14, 14, 14, 14 + clearance);
        DocumentPreview.Margin = ToolPreview.Margin = new Thickness(0, 0, 0, clearance);

        ChatPrompts.VerticalScrollBarVisibility = ChatInput.VerticalScrollBarVisibility =
            floating ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        if (!floating)
        {
            ChatPane.Width = ChatPane.Height = double.NaN;
            ChatPane.HorizontalAlignment = HorizontalAlignment.Stretch;
            ChatPane.VerticalAlignment = VerticalAlignment.Stretch;
            ChatPane.Margin = default;
            ChatPrompts.MaxHeight = ChatInput.MaxHeight = double.PositiveInfinity;
            return;
        }

        // Leave more room when there is a request to read before deciding.
        var size = !expandedChatOpen ? CompactChat : new Size(380, previewModel?.CurrentPrompt != null ? 560 : 400);
        var area = PreviewPane.Bounds.Size;
        ChatPane.Width = Math.Clamp(area.Width - 2 * ChatMargin, 0, size.Width);
        ChatPane.Height = Math.Clamp(area.Height - PreviewBar - 2 * ChatMargin, 0, size.Height);
        ChatPane.HorizontalAlignment = expandedChatLeft ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        ChatPane.VerticalAlignment = VerticalAlignment.Bottom;
        ChatPane.Margin = new Thickness(ChatMargin);
        // Bounded rows keep Send and the approval actions reachable by scrolling.
        var rows = Math.Max(0, ChatPane.Height - PreviewBar);
        ChatInput.MaxHeight = rows * .58;
        ChatPrompts.MaxHeight = rows * .36;
        var move = expandedChatLeft ? "Move chat to right corner" : "Move chat to left corner";
        AutomationProperties.SetName(ChatMove, move);
        ToolTip.SetTip(ChatMove, move);
    }
}
