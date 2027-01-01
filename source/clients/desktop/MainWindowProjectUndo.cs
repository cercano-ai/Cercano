using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Cercano.Desktop;

// Project Undo by keyboard: the platform Undo chord (Cmd+Z on macOS, Ctrl+Z elsewhere) reverses
// only the newest shared project action named by WorkspaceViewModel.ProjectUndoLabel (agent
// workspace history). There is no visible Undo row. The handler runs last (window bubble), so a
// focused text editor always keeps its own Undo, whether or not it had anything to undo.
// Refusals and failures still appear in ProjectUndoFeedback under the Projects heading.
public partial class MainWindow
{
    private WorkspaceViewModel? undoFeedbackModel;
    private string? undoFeedbackLabel; // the label the shown refusal applies to

    private void InitializeProjectUndo() => AddHandler(KeyDownEvent, ProjectUndoKey, RoutingStrategies.Bubble);

    private void ProjectUndoKey(object? sender, KeyEventArgs e)
    {
        if (e.Handled || !IsUndoChord(e) || TextEditingFocused(e.Source)) return;
        if (DataContext is not WorkspaceViewModel { CanOrganizeProjects: true, ChangingProjects: false } model ||
            model.ProjectUndoLabel == null) return;
        e.Handled = true;
        UndoProject(model);
    }

    private static bool IsUndoChord(KeyEventArgs e) =>
        Application.Current?.PlatformSettings?.HotkeyConfiguration.Undo is { Count: > 0 } undo
            ? undo.Any(g => g.Matches(e))
            : e.Key == Key.Z && e.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control);

    // Any text box (composer, rename field, search, dialogs) owns Cmd/Ctrl+Z while it has focus.
    private bool TextEditingFocused(object? source) =>
        (FocusManager?.GetFocusedElement() ?? source) is Visual focused &&
        focused.FindAncestorOfType<TextBox>(includeSelf: true) != null;

    private async void UndoProject(WorkspaceViewModel model)
    {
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
