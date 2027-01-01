using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Cercano.Desktop;

// A paint-only sibling of the chat button, like SidebarWorkingGlyph, at the row's right edge after
// the ellipsized title. Clicks pass through to the button, which also shows the tooltip. Hidden in
// the default mode, when the title keeps its full width.
internal sealed class SidebarModeIcon : Control
{
    public static readonly DirectProperty<SidebarModeIcon, string?> ModeNameProperty =
        AvaloniaProperty.RegisterDirect<SidebarModeIcon, string?>(nameof(ModeName), o => o.ModeName);

    // Named palette inks, so every theme (and a live theme switch) repaints the icon.
    public static readonly StyledProperty<IBrush?> PlanningInkProperty =
        AvaloniaProperty.Register<SidebarModeIcon, IBrush?>(nameof(PlanningInk));
    public static readonly StyledProperty<IBrush?> AutonomousInkProperty =
        AvaloniaProperty.Register<SidebarModeIcon, IBrush?>(nameof(AutonomousInk));

    private static readonly Geometry Checklist = Geometry.Parse("M0.8,2.8 L2,4 L4.2,1.4 M0.8,8.8 L2,10 L4.2,7.4 M6.4,3 H11.4 M6.4,9 H11.4");
    // A smooth horizontal lemniscate: each lobe is two cubic arcs, tangent-continuous through the crossing.
    private static readonly Geometry Infinity = Geometry.Parse(
        "M6,6 C7.2,4.2 8.2,3.6 9,3.6 C10.3,3.6 11.2,4.6 11.2,6 C11.2,7.4 10.3,8.4 9,8.4 C8.2,8.4 7.2,7.8 6,6 " +
        "C4.8,4.2 3.8,3.6 3,3.6 C1.7,3.6 0.8,4.6 0.8,6 C0.8,7.4 1.7,8.4 3,8.4 C3.8,8.4 4.8,7.8 6,6 Z");
    private SidebarEntry? entry;
    private bool attached;
    private string? modeName;

    static SidebarModeIcon() => AffectsRender<SidebarModeIcon>(PlanningInkProperty, AutonomousInkProperty);

    public SidebarModeIcon()
    {
        IsVisible = false;
        IsHitTestVisible = false;
        Focusable = false;
        Bind(PlanningInkProperty, new DynamicResourceExtension("Cyan"));
        Bind(AutonomousInkProperty, new DynamicResourceExtension("Lime"));
    }

    public IBrush? PlanningInk
    {
        get => GetValue(PlanningInkProperty);
        set => SetValue(PlanningInkProperty, value);
    }

    public IBrush? AutonomousInk
    {
        get => GetValue(AutonomousInkProperty);
        set => SetValue(AutonomousInkProperty, value);
    }

    internal ChatMode Mode { get; private set; }

    public string? ModeName
    {
        get => modeName;
        private set => SetAndRaise(ModeNameProperty, ref modeName, value);
    }

    internal IBrush? InkBrush => Mode switch
    {
        ChatMode.Planning => PlanningInk,
        ChatMode.Autonomous => AutonomousInk,
        _ => null
    };

    internal Color? Ink => (InkBrush as ISolidColorBrush)?.Color;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attached = true;
        WatchEntry(DataContext as SidebarEntry);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        attached = false;
        WatchEntry(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (attached) WatchEntry(DataContext as SidebarEntry);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private void WatchEntry(SidebarEntry? value)
    {
        if (entry != null)
        {
            entry.Model.ChatModeChanged -= ModeChanged;
            entry.Model.WorkingChatChanged -= WorkChanged;
            entry.Model.PropertyChanged -= ModelChanged;
        }
        entry = value is { Chat: not null } ? value : null;
        if (entry != null)
        {
            entry.Model.ChatModeChanged += ModeChanged;
            entry.Model.WorkingChatChanged += WorkChanged;
            entry.Model.PropertyChanged += ModelChanged;
            entry.Model.WatchChatMode(entry.Chat!.Id);
        }
        UpdateMode();
    }

    private void ModeChanged(string id)
    {
        if (entry?.Chat?.Id == id) UpdateMode();
    }

    // Selecting a chat can change which session owns this row's chat.
    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(WorkspaceViewModel.Selected) || entry?.Chat is not { } chat) return;
        entry.Model.WatchChatMode(chat.Id);
        UpdateMode();
    }

    private void WorkChanged(string id)
    {
        if (entry?.Chat?.Id == id && !entry.Model.IsChatWorking(id)) entry.Model.RefreshChatMode(id);
    }

    private void UpdateMode()
    {
        Mode = entry is { Chat: { } chat } ? entry.Model.ChatModeOf(chat.Id) : ChatMode.Default;
        ModeName = Mode switch
        {
            ChatMode.Planning => "Planning mode",
            ChatMode.Autonomous => "Autonomous mode",
            _ => null
        };
        AutomationProperties.SetName(this, ModeName);
        IsVisible = Mode != ChatMode.Default;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (Mode == ChatMode.Default || InkBrush is not { } ink) return;
        using var scale = context.PushTransform(Matrix.CreateScale(Bounds.Width / 12, Bounds.Height / 12));
        var pen = new Pen(ink, 1.4, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        context.DrawGeometry(null, pen, Mode == ChatMode.Planning ? Checklist : Infinity);
    }

    private sealed class Peer(SidebarModeIcon owner) : ControlAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
    }
}
