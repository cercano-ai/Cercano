using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;

namespace Cercano.Desktop;

public partial class MainWindow
{
    // Files dropped anywhere on the Main conversation (transcript, blank space,
    // prompts, composer) attach to the current draft. Sidebar, preview, tab strip,
    // find bar and task panes are not drop targets.
    private void InitializeChatDrop()
    {
        foreach (var area in new Control[] { MainTranscriptPane, ChatPrompts, ChatInput })
        {
            // Blank space must hit-test so the drop reaches this area.
            if (area is Panel panel) panel.Background ??= Brushes.Transparent;
            else if (area is TemplatedControl templated) templated.Background ??= Brushes.Transparent;
            DragDrop.SetAllowDrop(area, true);
            DragDrop.AddDragOverHandler(area, ChatAreaDragOver);
            DragDrop.AddDropHandler(area, ChatAreaDrop);
        }
    }

    // Composer re-checks chat identity, read-only and viewer state when it attaches.
    private bool ChatAreaAcceptsDrop() =>
        DataContext is WorkspaceViewModel { ShowComposer: true, ChangingChat: false, CanEditSelectedDraft: true } &&
        WorkspaceGrid.IsVisible && !SettingsRoot.IsVisible && Composer.IsEffectivelyVisible;

    private void ChatAreaDragOver(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        if (ChatAreaAcceptsDrop()) ChatEditor.DragOverFiles(e);
        else { e.DragEffects = DragDropEffects.None; e.Handled = true; }
    }

    private async void ChatAreaDrop(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        if (!ChatAreaAcceptsDrop()) { e.DragEffects = DragDropEffects.None; e.Handled = true; return; }
        await Composer.DropFilesAsync(e);
    }
}
