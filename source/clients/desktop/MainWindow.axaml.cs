using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Cercano.Desktop;

public class HistoryView : ScrollViewer
{
    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    public HistoryView() : this(false) { }

    internal Func<TimeSpan>? BannerElapsed { get; set; }

    private protected HistoryView(bool mainChat)
    {
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
        var epoch = System.Diagnostics.Stopwatch.GetTimestamp();
        DataContextChanged += (_, _) => Content = DataContext is TranscriptRows rows
            ? new TranscriptControl(rows, mainChat, () => BannerElapsed?.Invoke() ?? System.Diagnostics.Stopwatch.GetElapsedTime(epoch)) : null;
    }
}

public sealed class MainChatHistoryView : HistoryView
{
    public static readonly StyledProperty<ToolPrompt?> ApprovalProperty =
        AvaloniaProperty.Register<MainChatHistoryView, ToolPrompt?>(nameof(Approval));

    public ToolPrompt? Approval
    {
        get => GetValue(ApprovalProperty);
        set => SetValue(ApprovalProperty, value);
    }

    public MainChatHistoryView() : base(true)
    {
        PropertyChanged += (_, e) =>
        {
            if (e.Property == ApprovalProperty || e.Property == ContentProperty)
                (Content as TranscriptControl)?.SetApproval(Approval);
        };
    }
}

public partial class MainWindow : Window
{
    // Rollover buttons carry the decision in Tag ("true"/"false") because the
    // template binds to the immutable RolloverPrompt, not to commands.
    internal async void DecideRollover(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (DataContext is WorkspaceViewModel model && sender is Button { Tag: string tag, DataContext: RolloverPrompt prompt } &&
            bool.TryParse(tag, out var accept))
            await model.DecideRolloverAsync(prompt, accept);
    }

    internal async void ChooseImages(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        await Composer.AttachFilesAsync(async () => await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Attach images", AllowMultiple = true,
            FileTypeFilter = [new("Images") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif"] }]
        }));

    internal void ReturnSendFocusToComposer(object? sender, RoutedEventArgs args)
    {
        // Click runs before the command, which can hide or disable the focused Send button.
        if (sender is Button { IsFocused: true } &&
            Composer.Child is TextBox { IsEffectivelyVisible: true, IsEffectivelyEnabled: true, IsReadOnly: false } draft)
            draft.Focus();
    }

    // One dedicated setup wizard window per owner; both /setup and the
    // "Processing setup…" button route here. Routing settings remain
    // independently available in Settings.
    private SetupWizardWindow? setupWizard;
    private CancellationTokenSource? setupOpening;

    private async void OpenSetupWizard()
    {
        if (!IsVisible || setupOpening != null || DataContext is not WorkspaceViewModel model) return;
        if (setupWizard is { IsVisible: true })
        {
            setupWizard.Activate();
            return;
        }
        if (model.LoginSession is not ISetupWizardSession session)
        {
            // Viewer or disconnected sessions cannot run the wizard; keep
            // Routing settings available as the fallback surface.
            if (SettingsRoot.IsVisible) SelectPage("Routing");
            else { currentPage = "Routing"; OpenSettings(); }
            return;
        }
        using var opening = new CancellationTokenSource();
        setupOpening = opening;
        bool IsCurrent() => !opening.IsCancellationRequested && IsVisible &&
            ReferenceEquals(DataContext, model) && ReferenceEquals(model.LoginSession, session);
        try
        {
            var flow = await SetupWizardFlow.StartAsync(session, new SetupWizardStore(), opening.Token);
            if (!IsCurrent()) return;

            var wizard = new SetupWizardWindow(session, flow);
            wizard.Closed += (_, _) => { if (ReferenceEquals(setupWizard, wizard)) setupWizard = null; };
            wizard.Show(this);
            if (wizard.IsVisible) setupWizard = wizard;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Grpc.Core.RpcException or TimeoutException or OperationCanceledException)
        {
            if (IsCurrent()) model.ReportStatus("Could not open the setup wizard. Check the agent connection.");
        }
        finally
        {
            if (ReferenceEquals(setupOpening, opening)) setupOpening = null;
        }
    }

    private WorkspaceViewModel? browserModel;

    // Hosts only the selected chat's active, healthy browser surface below the trusted header.
    // Any other state (failure, close, chat or tab switch, shutdown) leaves the area empty.
    private void InitializeBrowserSurface()
    {
        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName is null or nameof(WorkspaceViewModel.BrowserView)) SyncBrowserSurface();
        }
        DataContextChanged += (_, _) =>
        {
            if (browserModel != null) browserModel.PropertyChanged -= Changed;
            browserModel = DataContext as WorkspaceViewModel;
            if (browserModel != null) browserModel.PropertyChanged += Changed;
            SyncBrowserSurface();
        };
    }

    private void SyncBrowserSurface()
    {
        var view = browserModel?.BrowserView;
        if (ReferenceEquals(BrowserSurfaceArea.Child, view)) return;
        BrowserSurfaceArea.Child = null;
        // A surface control already parented elsewhere is not stolen.
        if (view is { Parent: null }) BrowserSurfaceArea.Child = view;
    }

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(PointerPressedEvent, RenameSidebarChat, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, (_, _) => sidebarTitlePress = null, RoutingStrategies.Bubble, handledEventsToo: true);
        // These overlays cover the transcript without changing its layout or scroll state.
        void UpdateBannerOcclusion() => (MainHistory.Content as TranscriptControl)?.Banner?.SetObscured(
            HelpOverlay.IsVisible || PreviewOverlay.IsVisible || ProjectContextOverlay.IsVisible);
        HelpOverlay.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) UpdateBannerOcclusion(); };
        PreviewOverlay.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) UpdateBannerOcclusion(); };
        ProjectContextOverlay.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) UpdateBannerOcclusion(); };
        MainHistory.PropertyChanged += (_, e) => { if (e.Property == ContentControl.ContentProperty) UpdateBannerOcclusion(); };
        UpdateBannerOcclusion();
        Closed += (_, _) =>
        {
            var opening = setupOpening;
            setupOpening = null;
            opening?.Cancel();
            (DataContext as WorkspaceViewModel)?.ShutdownBrowsers();
            BrowserSurfaceArea.Child = null;
        };
        InitializeBrowserSurface();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is WorkspaceViewModel model)
            {
                model.PickProjectContext ??= ChooseProjectContext;
                model.OpenSetup = OpenSetupWizard;
                model.OpenContextSettings = () => { currentPage = "Context"; OpenSettings(); };
                model.OpenContextAction = name =>
                {
                    if (!Enum.TryParse(name, ignoreCase: true, out ContextCommand command)) return;
                    currentPage = "Context";
                    if (SettingsRoot.IsVisible) SelectPage("Context"); else OpenSettings();
                    // Pages are created lazily; run once the Context page exists and is shown.
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (settingsPages.TryGetValue("Context", out var page) && page.Content is UsageSettings usage)
                            _ = usage.GetVisualDescendants().OfType<ContextMaintenance>().FirstOrDefault()?.RunAsync(command);
                    }, DispatcherPriority.Background);
                };
                model.OpenHelp = OpenHelp;
                // The preview surface reports decoded pixel size for the toolbar.
                this.FindControl<ImageSurface>("PreviewSurface")!.Decoded = model.SetPreviewDimensions;
                model.OpenFind = query =>
                {
                    // Same guards as the keyboard shortcut in FindKeyDown.
                    if (HelpOverlay.IsVisible || SettingsRoot.IsVisible || !WorkspaceGrid.IsVisible || model.ChangingChat) return;
                    OpenFindBar(query);
                };
                model.OpenSettingsPage = page =>
                {
                    if (page == null) { OpenSettings(); return; }
                    if (SettingsRoot.IsVisible) SelectPage(page);
                    else { currentPage = page; OpenSettings(); }
                };
                model.OpenChatSearch = () =>
                {
                    // Reuse the pane layout path behind a ProjectsToggle click.
                    if (!ProjectsPane.IsVisible)
                        this.FindControl<ToggleButton>("ProjectsToggle")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    ChatSearch.Focus();
                };
                model.OpenRename = () =>
                {
                    if (model.Selected is { } selected && !model.Viewing) _ = RenameChatAsync(selected, model);
                };
                model.OpenSessionModel = () =>
                {
                    if (DataContext is WorkspaceViewModel sessionModel) OpenSessionModel(sessionModel);
                };
                model.RevealSidebarChat = RevealSidebarChat;
                model.PickExportTarget ??= ChooseExportTarget;
                model.CloseWindow = Close;
            }
        };
        // Another client may have renamed, created or deleted chats, or the agent may have
        // named this one, while the window was in the background.
        Activated += (_, _) => { if (DataContext is WorkspaceViewModel model) _ = model.RefreshOnActivationAsync(); };
        InitializePaneLayout();
        InitializePreviewModes();
        InitializeHelp();
        InitializeSettings();
        InitializePreviewEscape();
        InitializeFind();
        InitializeTaskTabTicker();
        InitializeInputPulse();
        InitializeModelPopover();
    }

    private TranscriptControl? VisibleTranscript =>
        MainHistory.IsEffectivelyVisible ? MainHistory.Content as TranscriptControl :
        TaskHistory.IsEffectivelyVisible ? TaskHistory.Content as TranscriptControl : null;

    private void JumpTranscriptToLatest(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (sender is Button { IsEffectivelyVisible: true } && VisibleTranscript is { Following: false } transcript)
            transcript.JumpToLatest();
    }

    private void FitImage(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        this.FindControl<ImageSurface>("PreviewSurface")!.Zoom(false);

    private void ActivatePreviewTab(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (sender is Button { DataContext: PreviewTab tab } && DataContext is WorkspaceViewModel vm)
            vm.ActivatePreviewTab(tab);
    }

    private void ClosePreviewTabButton(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (sender is Button { DataContext: PreviewTab tab } && DataContext is WorkspaceViewModel vm)
            vm.ClosePreviewTab(tab);
    }

    private void RetryBrowser(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        (DataContext as WorkspaceViewModel)?.RetryBrowser();

    private void TakeBrowserControl(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        (DataContext as WorkspaceViewModel)?.TakeBrowserControl();

    private void CloseBrowser(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        (DataContext as WorkspaceViewModel)?.CloseBrowser();

    private void GoBackBrowser(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        (DataContext as WorkspaceViewModel)?.BrowserBack();

    private void GoForwardBrowser(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        (DataContext as WorkspaceViewModel)?.BrowserForward();

    private void ReloadBrowser(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        (DataContext as WorkspaceViewModel)?.BrowserReload();

    private async void OpenBrowserExternally(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (DataContext is WorkspaceViewModel vm) await vm.OpenBrowserExternallyAsync();
    }

    private void ToggleToolPreviewDetails(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (sender is Button { DataContext: ToolPreviewCall call }) call.ToggleDetails();
    }

    private void ToggleToolPreviewRaw(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (sender is Button { DataContext: ToolPreviewCall call }) call.ToggleRaw();
    }

    private void ActualSize(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        this.FindControl<ImageSurface>("PreviewSurface")!.Zoom(true);

    private void ZoomOutImage(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        this.FindControl<ImageSurface>("PreviewSurface")!.Scale(.8);

    private void ZoomInImage(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        this.FindControl<ImageSurface>("PreviewSurface")!.Scale(1.25);

    // Study OpenExternal: export the raw image bytes to a private temporary
    // folder and hand them to the OS viewer.
    private async void OpenPreviewExternally(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (DataContext is not WorkspaceViewModel vm || sender is not Button { DataContext: PreviewTab tab }) return;
        if (vm.PreviewTabBlock(tab) is not { Data: { } bytes, MediaType: { } media }) return;
        try
        {
            var exports = Directory.CreateTempSubdirectory("Cercano-");
            var extension = media.ToLowerInvariant() switch
            {
                "image/png" => ".png",
                "image/jpeg" => ".jpg",
                "image/gif" => ".gif",
                _ => ".webp"
            };
            var path = Path.Combine(exports.FullName, $"{tab.TurnId}-{tab.BlockIndex}{extension}");
            await File.WriteAllBytesAsync(path, bytes);
            if (await StorageProvider.TryGetFileFromPathAsync(new Uri(path)) is { } file &&
                await Launcher.LaunchFileAsync(file)) return;
            vm.ReportStatus("No external viewer found.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            vm.ReportStatus("Could not open the image externally.");
        }
    }

    private void InitializePaneLayout()
    {
        var layout = new PaneLayout();
        var columns = this.FindControl<Grid>("WorkspaceGrid")!.ColumnDefinitions;
        var projects = this.FindControl<Grid>("ProjectsPane")!;
        var preview = this.FindControl<Grid>("PreviewPane")!;
        var projectsSplitter = this.FindControl<GridSplitter>("ProjectsSplitter")!;
        var previewSplitter = this.FindControl<GridSplitter>("PreviewSplitter")!;
        var projectsToggle = this.FindControl<ToggleButton>("ProjectsToggle")!;
        var previewToggle = this.FindControl<ToggleButton>("PreviewToggle")!;
        var width = Width;
        var applyingLayout = false;
        applyPaneLayout = ApplyLayout;

        WirePane(SidePane.Projects, columns[0], projectsToggle);
        WirePane(SidePane.Preview, columns[4], previewToggle);
        // Content opened into the preview (an examined tool group) reveals a hidden pane.
        WorkspaceViewModel? revealing = null;
        void Reveal()
        {
            layout.Reveal(SidePane.Preview, width);
            ApplyLayout();
        }
        // An automatically opened reply image shows a pane hidden only for width, never one the user hid.
        void AutoReveal()
        {
            layout.RevealUnlessHidden(SidePane.Preview, width);
            ApplyLayout();
        }
        void Track()
        {
            if (revealing != null)
            {
                revealing.RevealPreview -= Reveal;
                revealing.AutoRevealPreview -= AutoReveal;
            }
            revealing = DataContext as WorkspaceViewModel;
            if (revealing != null)
            {
                revealing.RevealPreview += Reveal;
                revealing.AutoRevealPreview += AutoReveal;
            }
        }
        DataContextChanged += (_, _) => Track();
        Track();
        SizeChanged += (_, e) =>
        {
            if (width == e.NewSize.Width) return;
            width = e.NewSize.Width;
            ApplyLayout();
        };
        ApplyLayout();

        void WirePane(SidePane pane, ColumnDefinition column, ToggleButton toggle)
        {
            toggle.Click += (_, _) =>
            {
                if (pane == SidePane.Preview && previewExpanded)
                {
                    CollapsePreview();
                    // Too narrow for the split: leaving the workspace already hid the preview.
                    if (!preview.IsVisible) return;
                }
                layout.Toggle(pane, width);
                ApplyLayout();
            };
            // GridSplitter writes the pixel column for both pointer and keyboard resizing.
            column.PropertyChanged += (_, e) =>
            {
                if (!applyingLayout && e.Property == ColumnDefinition.WidthProperty && column.Width.IsAbsolute)
                    layout.RememberWidth(pane, column.Width.Value);
            };
        }

        void ApplyLayout()
        {
            var sizes = layout.Measure(width);
            applyingLayout = true;
            try
            {
                // Only change the side panes. Keep the composer and transcript in the same visual tree.
                columns[2].MinWidth = sizes.EditorMinimum;
                ApplyPane(projects, projectsSplitter, projectsToggle, columns[0], columns[1],
                    sizes.ProjectsWidth, PaneLayout.ProjectsMinimum, sizes.ProjectsSplitterWidth);
                Grid.SetColumn(preview, previewExpanded ? 2 : 4);
                Grid.SetColumnSpan(preview, previewExpanded ? 3 : 1);
                if (previewExpanded)
                {
                    // The preview takes the whole area beside the sidebar; its split width is kept.
                    previewSplitter.IsVisible = false;
                    preview.IsVisible = true;
                    columns[4].MinWidth = 0;
                    columns[3].Width = columns[4].Width = new GridLength(0);
                    previewToggle.IsChecked = true;
                }
                else ApplyPane(preview, previewSplitter, previewToggle, columns[4], columns[3],
                    sizes.PreviewWidth, PaneLayout.PreviewMinimum, sizes.PreviewSplitterWidth);
            }
            finally { applyingLayout = false; }
        }
    }

    private static void ApplyPane(Control pane, GridSplitter splitter, ToggleButton toggle,
        ColumnDefinition column, ColumnDefinition divider, double width, double minimum, double dividerWidth)
    {
        var visible = width > 0;
        if (!visible && (pane.IsKeyboardFocusWithin || splitter.IsKeyboardFocusWithin))
            toggle.Focus();
        pane.IsVisible = splitter.IsVisible = visible;
        column.MinWidth = visible ? minimum : 0;
        column.Width = new GridLength(width);
        divider.Width = new GridLength(dividerWidth);
        toggle.IsChecked = visible;
    }

    // Called only for an actual selection or resume; runs after the rebuilt list is laid out.
    // Prefer the project row to its earlier Recents copy; a pinned row has no duplicate.
    private void RevealSidebarChat(string id) => Dispatcher.UIThread.Post(() =>
    {
        if (this.FindControl<ListBox>("ChatList") is { IsEffectivelyVisible: true } list &&
            list.Items.OfType<SidebarEntry>().FirstOrDefault(e => e.Chat?.Id == id && !e.HasProjectCopy) is { } entry)
        {
            list.UpdateLayout();
            list.ScrollIntoView(entry);
        }
    }, DispatcherPriority.Background);

    private void OpenSidebarChat(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (sender is not Button { IsEffectivelyEnabled: true, DataContext: SidebarEntry { Chat: { } chat } entry } ||
            !ReferenceEquals(DataContext, entry.Model) || OwnedWindows.Any(w => w.IsDialog)) return;

        if (sidebarTitlePress is { } press && ReferenceEquals(sender, press.Button))
            sidebarRenameClick = (press.Pointer, entry.Model, chat.Id, press.Bounds);

        entry.Open();
        // An explicit open also returns focus to the current draft on a re-click.
        // Do not retry after layout/history loading: the user may have moved focus.
        if (IsActive && entry.Model.Selected?.Id == chat.Id)
            Composer.FocusDraftForSidebarSwitch();
    }

    private async void StartSidebarChat(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button button || DataContext is not WorkspaceViewModel model) return;
        var newChat = model.IsNewChatAction;
        if (newChat) model.RecordNewChat(InteractionEvent.NewChatClick);
        if (!button.IsEffectivelyEnabled || !model.CanStartSidebarChat || OwnedWindows.Any(w => w.IsDialog))
        {
            if (newChat) model.RecordNewChat(InteractionEvent.NewChatBlocked);
            return;
        }

        // The ownership check disables the button and can clear its focus. Losing
        // focus that way is fine; gaining focus anywhere else cancels the handoff.
        var handOff = IsActive && button.IsFocused;
        void MovedFocus(object? _, FocusChangedEventArgs e)
        {
            if (!ReferenceEquals(e.Source, button)) handOff = false;
        }
        void DeactivatedWindow(object? _, EventArgs e) => handOff = false;
        AddHandler(GotFocusEvent, MovedFocus, RoutingStrategies.Bubble, handledEventsToo: true);
        Deactivated += DeactivatedWindow;
        try
        {
            if (await model.StartChat() && handOff && IsActive && ReferenceEquals(DataContext, model) &&
                !OwnedWindows.Any(w => w.IsDialog))
                Composer.FocusDraftForSidebarSwitch();
        }
        finally
        {
            RemoveHandler(GotFocusEvent, MovedFocus);
            Deactivated -= DeactivatedWindow;
        }
    }

    private async void ResumeChat(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not WorkspaceViewModel model) return;
        // Move focus before the Resume button is disabled. Never reclaim it on
        // completion: the user may have deliberately moved it during the wait.
        if (IsActive && sender is Button { IsFocused: true } &&
            model.CanResumeChat && !OwnedWindows.Any(w => w.IsDialog))
            Composer.FocusDraftForSidebarSwitch();
        await model.ResumeChat();
    }

    private void ChangeSidebarPage(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: SidebarEntry { Paging: true } page } button ||
            this.FindControl<ListBox>("ChatList") is not { } list) return;

        var index = list.Items.IndexOf(page);
        var restoreFocus = button.IsFocused;
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var offset = scroll?.Offset;
        page.ChangePage();
        list.UpdateLayout();
        if (scroll != null && offset.HasValue) scroll.Offset = offset.Value;
        if (!restoreFocus) return;

        // Replace keyboard focus at the paging boundary, not on the active chat or at the list top.
        var target = page.ShowFewer
            ? list.Items.OfType<SidebarEntry>().FirstOrDefault(e => e.Paging && !e.ShowFewer && e.PagingProject == page.PagingProject)
                ?? list.Items.OfType<SidebarEntry>().FirstOrDefault(e => page.PagingProject != null
                    ? e.ProjectKey == page.PagingProject : e.SectionHeader && e.Label == "RECENTS")
            : index >= 0 && index < list.Items.Count ? list.Items[index] as SidebarEntry : null;
        if (target == null) return;
        list.ScrollIntoView(target);
        list.UpdateLayout();
        if (list.ContainerFromItem(target) is { } container)
        {
            var focus = container.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.IsEffectivelyVisible);
            if (focus?.Focus(Avalonia.Input.NavigationMethod.Tab) != true)
                container.Focus(Avalonia.Input.NavigationMethod.Tab);
        }
    }

    // Design B recap preview: hover and keyboard focus only change what the fixed
    // recap pane shows; they never select, navigate or touch the list.
    private void SidebarRowEntered(object? sender, Avalonia.Input.PointerEventArgs args)
    {
        if (sender is Control { DataContext: SidebarEntry { Chat: { } chat, Model: var model } }) model.HoverSidebarChat(chat);
    }

    private void SidebarRowExited(object? sender, Avalonia.Input.PointerEventArgs args)
    {
        // Only this row's own preview is cleared, so enter/exit ordering between rows cannot race.
        if (sender is Control { DataContext: SidebarEntry { Chat: { } chat, Model: var model } })
            model.EndSidebarHover(chat);
    }

    private void SidebarRowGotFocus(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (sender is Control { DataContext: SidebarEntry { Chat: { } chat, Model: var model } }) model.FocusSidebarChat(chat);
    }

    private void SidebarRowLostFocus(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        // Focus moving between the row's own buttons keeps the preview.
        if (sender is Control { DataContext: SidebarEntry { Chat: { } chat, Model: var model }, IsKeyboardFocusWithin: false })
            model.EndSidebarFocus(chat);
    }

    private void TogglePlanMenu(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        // Same path as RenameChat: the menu's DataContext is the sidebar entry,
        // so act only when that chat is the owned selected chat.
        if (sender is not Avalonia.Controls.MenuItem { DataContext: SidebarEntry { Chat: { } chat, Model: var model } }
            || model.Viewing || model.Selected?.Id != chat.Id) return;
        _ = model.TogglePlan();
    }

    private async void RenameChat(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (sender is not MenuItem { DataContext: SidebarEntry { Chat: { } chat, Model: var model } }
            || model.Viewing) return;
        await RenameChatAsync(chat, model);
    }

    private (Button Button, IPointer Pointer, Rect Bounds)? sidebarTitlePress;
    private (IPointer Pointer, WorkspaceViewModel Model, string ChatId, Rect Bounds)? sidebarRenameClick;

    private async void RenameSidebarChat(object? sender, PointerPressedEventArgs args)
    {
        var firstClick = sidebarRenameClick;
        sidebarTitlePress = null;
        sidebarRenameClick = null;
        if (args.Pointer.Type != PointerType.Mouse ||
            args.GetCurrentPoint(null).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed ||
            args.Source is not Visual source || !ChatList.IsVisualAncestorOf(source)) return;

        var path = source.GetSelfAndVisualAncestors().TakeWhile(v => v != ChatList).OfType<Control>();
        if (path.Any(c => c.Classes.Contains("chat-action-strip"))) return;

        if (args.ClickCount == 1 && path.OfType<Button>().FirstOrDefault() is { IsEffectivelyEnabled: true } button &&
            button.Classes.Contains("chat-open") && button.TranslatePoint(default, this) is { } origin)
            sidebarTitlePress = (button, args.Pointer, new Rect(origin, button.Bounds.Size));

        // The completed first click navigates immediately, which can rebuild or scroll the list.
        // Keep its target if the second press still lands in the original title area.
        if (args.ClickCount != 2 || firstClick is not { } click || click.Pointer != args.Pointer ||
            !click.Bounds.Contains(args.GetPosition(this)) || !ReferenceEquals(DataContext, click.Model) ||
            click.Model.Viewing || click.Model.Selected is not { } chat || chat.Id != click.ChatId ||
            OwnedWindows.Any(w => w.IsDialog)) return;

        args.Handled = true;
        await RenameChatAsync(chat, click.Model);
    }

    private async Task RenameChatAsync(ChatSummary chat, WorkspaceViewModel model)
    {
        var title = new TextBox { Text = chat.Title, PlaceholderText = "Chat title" };
        var save = new Button { Content = "Rename", IsDefault = true, IsEnabled = false };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var saving = false;
        var feedback = new TextBlock { IsVisible = false, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var dialog = new Window
        {
            Title = "Rename chat", Width = 380, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = false,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(18), Spacing = 14,
                Children = { title, feedback, new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Children = { cancel, save }
                } }
            }
        };
        dialog.Opened += (_, _) => { title.Focus(); title.SelectAll(); };
        // Compare with the live title, not the row snapshot: a rename, reload or recap may change
        // it while the dialog is open. An untouched box follows the live title.
        var shown = chat.Title;
        var edited = false;
        void Refresh()
        {
            var live = model.CurrentTitle(chat.Id);
            if (!edited && live != null && live != shown)
            {
                // Avalonia retains the old selection indices when Text changes.
                var wasAllSelected = shown.Length > 0 && title.SelectedText == shown;
                shown = live;
                title.Text = live;
                if (wasAllSelected) title.SelectAll();
                edited = false;
            }
            save.IsEnabled = !saving && live != null && !string.IsNullOrWhiteSpace(title.Text) && title.Text.Trim() != live;
        }
        title.TextChanged += (_, _) =>
        {
            if (title.Text != shown) edited = true;
            Refresh();
        };
        void Inventory(object? _, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(WorkspaceViewModel.Chats)) Refresh();
        }
        model.PropertyChanged += Inventory;
        cancel.Click += (_, _) => dialog.Close();
        save.Click += async (_, _) =>
        {
            if (saving || !save.IsEnabled || title.Text?.Trim() is not { Length: > 0 } name) return;
            saving = true;
            title.IsReadOnly = true;
            cancel.IsEnabled = save.IsEnabled = false;
            feedback.Text = "Saving…";
            feedback.IsVisible = true;
            var confirmed = await model.RenameAsync(chat, name);
            if (!dialog.IsVisible) return;
            if (confirmed)
            {
                dialog.Close();
                return;
            }
            saving = false;
            title.IsReadOnly = false;
            cancel.IsEnabled = true;
            feedback.Text = model.Status;
            Refresh();
            title.Focus();
        };
        try { await dialog.ShowDialog(this); }
        finally { model.PropertyChanged -= Inventory; }
    }
}
