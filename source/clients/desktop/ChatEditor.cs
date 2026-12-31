using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Utilities;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;

namespace Cercano.Desktop;

/// <summary>Workspace composer. Inherits the WorkspaceViewModel as its DataContext and owns its Child.</summary>
public sealed partial class ChatEditor : Decorator, IWeakEventSubscriber<PropertyChangedEventArgs>
{
    public static readonly StyledProperty<KeyGesture?> SendGestureProperty =
        AvaloniaProperty.Register<ChatEditor, KeyGesture?>(nameof(SendGesture),
            new KeyGesture(Key.Enter));

    /// <summary>The exact submit chord, or null to disable keyboard submission.</summary>
    public KeyGesture? SendGesture
    {
        get => GetValue(SendGestureProperty);
        set => SetValue(SendGestureProperty, value);
    }

    private static readonly WeakEvent<WorkspaceViewModel, PropertyChangedEventArgs> ModelChanged =
        WeakEvent.Register<WorkspaceViewModel, PropertyChangedEventArgs>((model, handler) =>
        {
            PropertyChangedEventHandler forward = (_, e) => handler(model, e);
            model.PropertyChanged += forward;
            return () => model.PropertyChanged -= forward;
        });

    private int textSize = 16;
    internal void SetTextSize(int size)
    {
        textSize = size;
        foreach (var box in editors.Values) box.FontSize = size;
    }

    private readonly Dictionary<string, DraftBox> editors = new(StringComparer.Ordinal);
    private readonly HashSet<(PhysicalKey Physical, Key Logical)> down = [];
    private WorkspaceViewModel? workspace;
    private TopLevel? root;

    public ChatEditor()
    {
        ListenForKeys(this);
        DragDrop.SetAllowDrop(this, true);
        DragDrop.AddDragOverHandler(this, (_, e) => DragOverFiles(e));
        DragDrop.AddDropHandler(this, async (_, e) => await DropFilesAsync(e));
    }

    // Shared by the prompt and the rest of the Main conversation area so every drop
    // is handled once and attaches through the same guarded path as + Image.
    internal static void DragOverFiles(DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        e.DragEffects &= DragDropEffects.Copy;
        e.Handled = true;
    }

    internal async Task DropFilesAsync(DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        e.Handled = true;
        e.DragEffects &= DragDropEffects.Copy;
        if (e.DragEffects == DragDropEffects.Copy)
            await AttachFilesAsync(() => Task.FromResult<IReadOnlyList<IStorageItem>>(
                e.DataTransfer.TryGetFiles()?.ToArray() ?? []));
    }

    internal void FocusDraftForSidebarSwitch()
    {
        if (workspace is not { ShowComposer: true } model ||
            Child is not DraftBox { IsEffectivelyVisible: true, IsEffectivelyEnabled: true, IsReadOnly: false } box ||
            !IsCurrent(model, box) || !box.Focus()) return;

        // Keep the saved caret but don't let immediate typing replace a retained selection.
        box.SelectionStart = box.SelectionEnd = box.CaretIndex;
    }

    public async Task AttachFilesAsync(Func<Task<IReadOnlyList<IStorageItem>>> choose)
    {
        if (Child is not DraftBox box || workspace is not { Viewing: false } model ||
            !IsCurrent(model, box) || box.IsReadOnly || !IsEffectivelyVisible || model.ChangingChat) return;
        using var edit = model.BeginDraftInput();
        var before = (box.Text, box.SelectionStart, box.SelectionEnd);
        bool Current() => IsCurrent(model, box) && !box.IsReadOnly && IsEffectivelyVisible && !model.ChangingChat &&
            before == (box.Text, box.SelectionStart, box.SelectionEnd);
        try
        {
            var files = await choose();
            if (files.Count == 0 || !Current()) return;
            var paths = files.Select(f => f is IStorageFile && f.Path.IsFile && string.IsNullOrEmpty(f.Path.Host)
                ? f.TryGetLocalPath() ?? "" : "").ToArray();
            var images = await ImagePaste.ReadFilesAsync(paths, CancellationToken.None);
            if (!Current()) return;
            if (images.Count != files.Count) model.AttachmentFailed();
            else if (model.RegisterImages(images) is { } markers)
            {
                box.SelectedText = markers;
                box.Focus();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            if (Current()) model.AttachmentFailed();
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        var next = DataContext as WorkspaceViewModel;
        if (ReferenceEquals(next, workspace)) return;
        if (workspace != null) ModelChanged.Unsubscribe(workspace, this);
        workspace = next;
        editors.Clear();
        Child = null;
        if (next == null) return;
        ModelChanged.Subscribe(next, this);
        RefreshDraft(next);
    }

    void IWeakEventSubscriber<PropertyChangedEventArgs>.OnEvent(object? sender, WeakEvent ev, PropertyChangedEventArgs e)
    {
        if (sender is not WorkspaceViewModel model ||
            e.PropertyName is not (null or "" or nameof(WorkspaceViewModel.Selected) or nameof(WorkspaceViewModel.Draft)
                or nameof(WorkspaceViewModel.Suggestion) or nameof(WorkspaceViewModel.DraftHandoffPending))) return;
        if (CheckAccess()) RefreshDraft(model);
        else Dispatcher.Post(() => RefreshDraft(model));
    }

    private void RefreshDraft(WorkspaceViewModel model)
    {
        if (!ReferenceEquals(model, workspace)) return;
        var id = DraftId(model);
        if (!editors.TryGetValue(id, out var editor))
        {
            editor = new DraftBox(id) { FontSize = textSize };
            editor.PastingFromClipboard += Paste;
            editor.ImageMarkerDeleted += image => { if (IsCurrent(model, editor)) model.DetachImage(image); };
            editor.CuttingToClipboard += (_, _) => { if (IsCurrent(model, editor)) model.DeletingSelection(); };
            editor.Bind(TextBox.BackgroundProperty, new DynamicResourceExtension("Surface"));
            // Capture the owner and key, never give a retained TextBox a TwoWay binding
            // to a Draft path whose target changes with the workspace selection.
            editor.PropertyChanged += (_, args) =>
            {
                if (args.Property != TextBox.TextProperty || !IsCurrent(model, editor)) return;
                var text = editor.Text ?? "";
                if (model.Draft != text) model.Draft = text;
            };
            editors.Add(id, editor);
        }

        // The terminal renders the follow-up prompt as ghost text in the empty
        // input: the suggestion takes over the placeholder until it is used.
        var suggestion = model.Suggestion;
        var placeholder = suggestion.Length == 0 ? "Message Cercano…" : suggestion;
        if (editor.PlaceholderText != placeholder) editor.PlaceholderText = placeholder;

        editor.IsReadOnly = model.DraftHandoffPending;

        // Avoid resetting native undo/selection by echoing unchanged text when switching chats.
        if (editor.Text != model.Draft) editor.Text = model.Draft;
        editor.Images = model.Thumbnails;
        if (!IsCurrent(model, editor) && ReferenceEquals(model, workspace) && id == DraftId(model))
        {
            var restoreFocus = Child?.IsFocused == true;
            Child = editor;
            if (restoreFocus && IsCurrent(model, editor)) editor.Focus();
        }
    }

    private async void Paste(object? sender, RoutedEventArgs args)
    {
        if (sender is not DraftBox box || args is not PastingFromClipboardEventArgs { Clipboard: { } clipboard } ||
            workspace is not { } model || !IsCurrent(model, box) || box.IsReadOnly || model.Viewing) return;
        args.Handled = true;
        if (model.ChangingChat) return;
        using var edit = model.BeginDraftInput();
        var before = (box.Text, box.SelectionStart, box.SelectionEnd);
        try
        {
            var text = await clipboard.TryGetTextAsync();
            IReadOnlyList<SavedBlock> images;
            if (string.IsNullOrEmpty(text))
            {
                using var bitmap = await clipboard.TryGetBitmapAsync();
                if (bitmap == null) return;
                var size = bitmap.PixelSize;
                if (size.Width > 16384 || size.Height > 16384 || (long)size.Width * size.Height > 16_000_000)
                {
                    model.PasteFailed();
                    return;
                }
                using var png = new MemoryStream();
                await Task.Run(() => bitmap.Save(png, new PngBitmapEncoderOptions()));
                if (png.Length > 20 << 20)
                {
                    model.PasteFailed();
                    return;
                }
                images = [new("", "image/png", png.ToArray())];
            }
            else images = await ImagePaste.ReadAsync(text, CancellationToken.None);
            if (!IsCurrent(model, box) || !IsEffectivelyVisible || box.IsReadOnly || model.ChangingChat ||
                before != (box.Text, box.SelectionStart, box.SelectionEnd)) return;
            var insertion = images.Count == 0 ? text : model.RegisterImages(images);
            if (insertion != null) box.SelectedText = insertion;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            model.PasteFailed();
        }
    }

    private static string DraftId(WorkspaceViewModel model) => model.Selected?.Id ?? "";

    private bool IsCurrent(WorkspaceViewModel model, DraftBox editor) =>
        ReferenceEquals(workspace, model) && ReferenceEquals(Child, editor) && editor.DraftId == DraftId(model);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this) is not { } topLevel) return;
        root = topLevel;
        StopListeningForKeys(this);
        ListenForKeys(topLevel);
        if (topLevel is WindowBase window) window.Deactivated += OnDeactivated;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (root != null)
        {
            if (root is WindowBase window) window.Deactivated -= OnDeactivated;
            StopListeningForKeys(root);
            root = null;
            ListenForKeys(this);
        }
        down.Clear();
        base.OnDetachedFromVisualTree(e);
    }

    private void ListenForKeys(InputElement target)
    {
        target.AddHandler(KeyDownEvent, OnKeyDownTunnel, RoutingStrategies.Tunnel, handledEventsToo: true);
        target.AddHandler(KeyUpEvent, OnKeyUpTunnel, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void StopListeningForKeys(InputElement target)
    {
        target.RemoveHandler(KeyDownEvent, OnKeyDownTunnel);
        target.RemoveHandler(KeyUpEvent, OnKeyUpTunnel);
    }

    private void OnDeactivated(object? sender, EventArgs e) => down.Clear();
    private void OnKeyUpTunnel(object? sender, KeyEventArgs e) => down.Remove(KeyIdentity(e));

    // Avalonia 12 doesn't expose a repeat flag. Track key-up at the root so it
    // still releases the latch when Send changes chat or focus changes controls.
    private static (PhysicalKey, Key) KeyIdentity(KeyEventArgs e) =>
        e.PhysicalKey == PhysicalKey.None ? (PhysicalKey.None, e.Key) : (e.PhysicalKey, Key.None);

    private async void OnKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        var firstDown = down.Add(KeyIdentity(e));
        if (e.Handled || workspace is not { } model || e.Source is not DraftBox editor ||
            !IsCurrent(model, editor)) return;
        if (e.Key is Key.Back or Key.Delete && editor.SelectionStart != editor.SelectionEnd && !editor.IsReadOnly &&
            editor.CanInterceptSend) model.DeletingSelection();
        // Tab accepts the follow-up prompt exactly as the terminal does: it only
        // fills the draft, it never sends. With a non-empty draft Tab is unchanged.
        if (e.Key == Key.Tab && e.KeyModifiers == KeyModifiers.None && editor.CanInterceptSend && !model.ChangingChat)
        {
            var suggestion = string.IsNullOrEmpty(editor.Text) ? model.Suggestion : "";
            if (suggestion.Length == 0) return;
            e.Handled = true;
            if (!firstDown || editor.IsReadOnly || model.Viewing) return;
            // CanSend is evaluated with the suggestion as the value to insert.
            editor.Text = suggestion;
            if (model.CanSend)
            {
                model.ClearSuggestion();
                editor.SelectionStart = editor.SelectionEnd = editor.Text.Length;
                editor.Focus();
            }
            else editor.Text = "";
            return;
        }
        // Shift+Enter always adds a line, whatever the send gesture is. The
        // insert is explicit so newline behavior never depends on the TextBox
        // theme's modifier handling.
        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Shift && editor.CanInterceptSend)
        {
            e.Handled = true;
            if (!editor.IsReadOnly && !model.Viewing) editor.SelectedText = "\n";
            return;
        }
        if (e.Key == Key.Up && e.KeyModifiers == KeyModifiers.None && editor.CanInterceptSend && !model.ChangingChat &&
            !editor.IsReadOnly && !model.Viewing && string.IsNullOrEmpty(editor.Text) &&
            firstDown && model.TryUnstageLast())
        {
            e.Handled = true;
            editor.SelectionStart = editor.SelectionEnd = editor.Text?.Length ?? 0;
            return;
        }
        // Exact Ctrl+C clears the draft, as in the terminal. Where Ctrl+C is the
        // system copy chord (not macOS, which copies with Cmd+C) a selection is still copied.
        if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control && editor.CanInterceptSend &&
            (OperatingSystem.IsMacOS() || editor.SelectionStart == editor.SelectionEnd) &&
            !editor.IsReadOnly && !model.Viewing && !model.ChangingChat)
        {
            e.Handled = true;
            if (!firstDown || string.IsNullOrEmpty(editor.Text)) return;
            // Replace the selection rather than assign Text so the clear stays undoable.
            model.DeletingSelection();
            editor.SelectAll();
            editor.SelectedText = "";
            return;
        }
        if (SendGesture?.Matches(e) != true) return;
        if (!editor.CanInterceptSend)
        {
            if (firstDown) model.RecordShortcut(InteractionOutcome.EditorUnavailable);
            return;
        }

        // A recognized chord is not a newline, even when sending is blocked.
        e.Handled = true;
        if (!firstDown) return;
        var outcome = editor.IsReadOnly || model.Viewing ? InteractionOutcome.ReadOnly
            : model.CanSubmit ? InteractionOutcome.Allowed : InteractionOutcome.Blocked;
        var scope = model.RecordShortcut(outcome);
        if (outcome == InteractionOutcome.Allowed) await model.SubmitFromShortcut(scope);
    }

    private sealed class DraftBox : TextBox
    {
        private TextPresenter? presenter;
        private IReadOnlyList<DraftImage> images = [];

        /// The images attached to the current text.
        internal IReadOnlyList<DraftImage> Images
        {
            get => images;
            set
            {
                if (images.SequenceEqual(value)) return;
                images = value;
                (presenter as DraftPresenter)?.RefreshMarkers();
            }
        }
        internal event Action<DraftImage>? ImageMarkerDeleted;

        public DraftBox(string draftId)
        {
            DraftId = draftId;
            AcceptsReturn = true;
            ClearSelectionOnLostFocus = false;
            TextWrapping = TextWrapping.Wrap;
            PlaceholderText = "Message Cercano…";
            FontSize = 16;
            MinHeight = 68;
            MaxHeight = 170;
            BorderThickness = new Thickness(0);
            Template = DraftPresenter.BoxTemplate;
        }

        internal string DraftId { get; }
        protected override Type StyleKeyOverride => typeof(TextBox);

        // Use the same preedit state TextBox itself checks for native key editing.
        internal bool CanInterceptSend => presenter != null && string.IsNullOrEmpty(presenter.PreeditText);

        protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
        {
            base.OnApplyTemplate(e);
            presenter = e.NameScope.Find<TextPresenter>("PART_TextPresenter");
        }

        // Select the attached marker beside the caret and let the native key delete it,
        // which keeps the caret and undo handling identical to any other deletion.
        protected override void OnKeyDown(KeyEventArgs e)
        {
            DraftImage? deleted = null;
            if (e.Key is Key.Back or Key.Delete && !IsReadOnly && CanInterceptSend && SelectionStart == SelectionEnd &&
                Application.Current?.PlatformSettings?.HotkeyConfiguration.Cut.Any(cut => cut.Matches(e)) != true)
            {
                var caret = CaretIndex;
                foreach (var (start, length, image) in WorkspaceViewModel.ImageMarkers(Text, images))
                {
                    if (caret != (e.Key == Key.Back ? start + length : start)) continue;
                    SelectionStart = e.Key == Key.Back ? start : start + length;
                    SelectionEnd = caret;
                    deleted = image;
                    break;
                }
            }
            base.OnKeyDown(e);
            if (deleted != null) ImageMarkerDeleted?.Invoke(deleted);
        }
    }
}
