using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Cercano.Desktop;

// Task tab spinner clock (terminal parity: the shared 80ms progress tick that owns
// workingAgentFrame). It runs only while this window is loaded, the workspace
// strip is showing, and at least one visible tab is working; otherwise it stops.
public partial class MainWindow
{
    private DispatcherTimer? taskTabTicker;
    private WorkspaceViewModel? taskTabModel;
    private bool taskTabLoaded;

    internal bool TaskTabTickerRunning => taskTabTicker?.IsEnabled == true;

    private void InitializeTaskTabTicker()
    {
        taskTabTicker = new DispatcherTimer(TaskTabAccessories.FrameInterval, DispatcherPriority.Render, (_, _) =>
        {
            if (DataContext is WorkspaceViewModel vm) vm.AdvanceTaskTabFrame(DateTimeOffset.UtcNow);
            UpdateTaskTabTicker();
        });
        Loaded += (_, _) => { taskTabLoaded = true; UpdateTaskTabTicker(); };
        Unloaded += (_, _) => { taskTabLoaded = false; UpdateTaskTabTicker(); };
        Closed += (_, _) => { taskTabLoaded = false; WatchTaskTabs(null); UpdateTaskTabTicker(); };
        DataContextChanged += (_, _) => WatchTaskTabs(DataContext as WorkspaceViewModel);
        WorkspaceGrid.PropertyChanged += (_, e) => { if (e.Property == Visual.IsVisibleProperty) UpdateTaskTabTicker(); };
    }

    private void WatchTaskTabs(WorkspaceViewModel? model)
    {
        if (taskTabModel != null) taskTabModel.PropertyChanged -= TaskTabModelChanged;
        taskTabModel = model;
        if (model != null) model.PropertyChanged += TaskTabModelChanged;
        UpdateTaskTabTicker();
    }

    private void TaskTabModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkspaceViewModel.HasWorkingTaskTabs) or nameof(WorkspaceViewModel.TaskTabs))
            UpdateTaskTabTicker();
    }

    private void UpdateTaskTabTicker()
    {
        if (taskTabTicker == null) return;
        var run = taskTabLoaded && IsVisible && WorkspaceGrid.IsVisible && taskTabModel is { HasWorkingTaskTabs: true };
        if (run && !taskTabTicker.IsEnabled)
        {
            taskTabModel!.AdvanceTaskTabFrame(DateTimeOffset.UtcNow);
            taskTabTicker.Start();
        }
        else if (!run && taskTabTicker.IsEnabled) taskTabTicker.Stop();
    }
}
