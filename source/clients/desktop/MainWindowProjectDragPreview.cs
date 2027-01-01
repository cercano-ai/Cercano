using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Cercano.Desktop;

// While a sidebar chat is dragged toward a project header, a compact copy of its row follows the
// pointer. It lives on the window's overlay layer, never takes hit tests (so DropHeaderAt and the
// header highlight see through it), paints only dynamic palette brushes, and is removed whenever
// the drag ends: drop, Escape, capture loss, or a workspace/read-only change.
public partial class MainWindow
{
    internal const string ProjectDragPreviewClass = "project-drag-preview";
    private static readonly Point ProjectDragPreviewOffset = new(14, 12);
    private const double ProjectDragPreviewMaxWidth = 240;
    private Border? projectDragPreview;
    private WorkspaceViewModel? projectDragModel;

    private void InitializeProjectDragPreview()
    {
        DataContextChanged += (_, _) =>
        {
            if (projectDragModel != null) projectDragModel.PropertyChanged -= ProjectDragModelChanged;
            projectDragModel = DataContext as WorkspaceViewModel;
            if (projectDragModel != null) projectDragModel.PropertyChanged += ProjectDragModelChanged;
            EndProjectDrag();
        };
    }

    // A read-only view (or projects disappearing) cancels the drag the same way Escape does.
    private void ProjectDragModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (projectDrag != null && sender is WorkspaceViewModel { CanOrganizeProjects: false }) EndProjectDrag();
    }

    private void ShowProjectDragPreview(string title, PointerEventArgs e)
    {
        if (OverlayLayer.GetOverlayLayer(this) is not { } overlay) return;
        if (projectDragPreview == null)
        {
            var text = new TextBlock
            {
                Text = title,
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            if (OperatingSystem.IsMacOS()) text.FontFamily = new FontFamily("Menlo");
            text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("Strong"));
            var rail = new Border { Width = 3, Margin = new Thickness(0, 5), CornerRadius = new CornerRadius(1.5),
                HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false };
            rail.Bind(Border.BackgroundProperty, rail.GetResourceObservable("Orange"));
            var row = new Border
            {
                Classes = { ProjectDragPreviewClass },
                Padding = new Thickness(12, 5),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Opacity = 0.92,
                MaxWidth = Math.Min(ProjectDragPreviewMaxWidth, Math.Max(120, ChatList.Bounds.Width - 16)),
                IsHitTestVisible = false,
                Focusable = false,
                Child = new Panel { Children = { rail, text }, IsHitTestVisible = false },
            };
            text.Margin = new Thickness(8, 0, 0, 0);
            row.Bind(Border.BackgroundProperty, row.GetResourceObservable("Selected"));
            row.Bind(Border.BorderBrushProperty, row.GetResourceObservable("Line"));
            AutomationProperties.SetAccessibilityView(row, AccessibilityView.Raw);
            projectDragPreview = row;
            overlay.Children.Add(row);
        }
        MoveProjectDragPreview(e);
    }

    private void MoveProjectDragPreview(PointerEventArgs e)
    {
        if (projectDragPreview == null || OverlayLayer.GetOverlayLayer(this) is not { } overlay) return;
        var at = e.GetPosition(overlay) + ProjectDragPreviewOffset;
        Canvas.SetLeft(projectDragPreview, at.X);
        Canvas.SetTop(projectDragPreview, at.Y);
    }

    private void HideProjectDragPreview()
    {
        if (projectDragPreview == null) return;
        (projectDragPreview.Parent as Panel)?.Children.Remove(projectDragPreview);
        projectDragPreview = null;
    }
}
