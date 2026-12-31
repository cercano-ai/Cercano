using System.ComponentModel;
using Avalonia.Interactivity;

namespace Cercano.Desktop;

// Phase 3 item 4: the labeled project Undo control. It reverses only the newest shared project
// action named by WorkspaceViewModel.ProjectUndoLabel (agent workspace history). It is a plain
// button with no window-level key binding, so Ctrl/Cmd+Z stays with the focused text editor.
public partial class MainWindow
{
    private WorkspaceViewModel? undoFeedbackModel;
    private string? undoFeedbackLabel; // the label the shown refusal applies to

    private async void UndoProject(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel { CanOrganizeProjects: true } model || model.ProjectUndoLabel == null) return;
        WatchUndoFeedback(model);
        ShowUndoFeedback(null, null);
        var label = model.ProjectUndoLabel;
        var outcome = await model.UndoProjectAsync();
        if (!ReferenceEquals(DataContext, model)) return;
        if (outcome == ProjectOutcome.Conflict)
        {
            var reasons = model.ProjectUndoConflicts;
            ShowUndoFeedback(reasons.Count == 0 ? model.Status : $"{model.Status} {string.Join(" ", reasons)}", label);
        }
        else if (outcome is not (ProjectOutcome.Applied or ProjectOutcome.NoOp))
            ShowUndoFeedback(model.Status, label);
    }

    private void ShowUndoFeedback(string? text, string? label)
    {
        undoFeedbackLabel = label;
        ProjectUndoFeedback.Text = text;
        ProjectUndoFeedback.IsVisible = !string.IsNullOrEmpty(text);
    }

    // A refusal describes one specific action; hide it once the next Undo names something else.
    private void WatchUndoFeedback(WorkspaceViewModel model)
    {
        if (ReferenceEquals(undoFeedbackModel, model)) return;
        if (undoFeedbackModel != null) undoFeedbackModel.PropertyChanged -= UndoLabelChanged;
        undoFeedbackModel = model;
        model.PropertyChanged += UndoLabelChanged;
    }

    private void UndoLabelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(WorkspaceViewModel.ProjectUndoLabel) || sender is not WorkspaceViewModel model) return;
        if (!ReferenceEquals(DataContext, model) || (undoFeedbackLabel != null && model.ProjectUndoLabel != undoFeedbackLabel))
            ShowUndoFeedback(null, null);
    }
}
