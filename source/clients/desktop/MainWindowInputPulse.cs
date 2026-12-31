using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Cercano.Desktop;

public partial class MainWindow
{
    private readonly SolidColorBrush inputPulseBrush = new();
    private readonly Dictionary<Border, Border> inputPulseRows = new();
    private DispatcherTimer inputPulseTimer = null!;
    private WorkspaceViewModel? inputPulseModel;
    private bool inputPulseLoaded;
    private bool inputPulseClosed;
    private long inputPulseStart;

    internal bool InputPulseRunning => inputPulseTimer.IsEnabled;

    private void InitializeInputPulse()
    {
        inputPulseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        inputPulseTimer.Tick += (_, _) => PaintInputPulse();
        Loaded += (_, _) => { inputPulseLoaded = true; UpdateInputPulse(); };
        Unloaded += (_, _) => { inputPulseLoaded = false; UpdateInputPulse(); };
        Closed += (_, _) => { inputPulseClosed = true; WatchInputPulse(null); };
        DataContextChanged += (_, _) => WatchInputPulse(DataContext as WorkspaceViewModel);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty || e.Property == WindowStateProperty || e.Property == IsActiveProperty)
                UpdateInputPulse();
        };
    }

    private void WatchInputPulse(WorkspaceViewModel? model)
    {
        if (inputPulseModel != null) inputPulseModel.PropertyChanged -= InputPulseChanged;
        inputPulseModel = inputPulseClosed ? null : model;
        if (inputPulseModel != null) inputPulseModel.PropertyChanged += InputPulseChanged;
        UpdateInputPulse();
    }

    private void InputPulseChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The aggregate can stay true while membership changes.
        if (e.PropertyName == nameof(WorkspaceViewModel.HasPendingInput)) UpdateInputPulse();
    }

    private void UpdateInputPulse()
    {
        bool run = inputPulseLoaded && !inputPulseClosed && IsVisible && WindowState != WindowState.Minimized &&
            inputPulseModel is { HasPendingInput: true };
        if (run && !InputPulseRunning)
        {
            inputPulseStart = Stopwatch.GetTimestamp();
            PaintInputPulse();
            inputPulseTimer.Start();
        }
        else if (!run && InputPulseRunning) inputPulseTimer.Stop();

        // The title bar calls for attention only from the background; a focused window keeps its
        // normal title while the sidebar rows keep pulsing. Focus never clears the pending state.
        bool header = run && !IsActive;
        HeaderDragSurface.Background = header ? inputPulseBrush : Brushes.Transparent;
        AppHeader.Classes.Set("input-pending", header);
        foreach (var (row, layer) in inputPulseRows) UpdateInputPulseRow(row, layer);
    }

    private void PaintInputPulse()
    {
        // Resolve the current theme on the frame clock, including same-variant palette switches.
        if (!this.TryFindResource("Deep", ActualThemeVariant, out var deep) || deep is not ISolidColorBrush bg ||
            !this.TryFindResource("Lime", ActualThemeVariant, out var accent) || accent is not ISolidColorBrush fg) return;

        // Same RGB interpolation and 2.4-second cosine as the terminal. Only this shared brush
        // changes on each frame; membership never changes the sidebar items or their layout.
        double phase = Stopwatch.GetElapsedTime(inputPulseStart).TotalSeconds % 2.4 / 2.4;
        double strength = .12 + .24 * (1 - Math.Cos(2 * Math.PI * phase)) / 2;
        static byte Mix(byte from, byte to, double amount) => (byte)(from + (to - from) * amount);
        inputPulseBrush.Color = Color.FromRgb(Mix(bg.Color.R, fg.Color.R, strength),
            Mix(bg.Color.G, fg.Color.G, strength), Mix(bg.Color.B, fg.Color.B, strength));
    }

    private void InputPulseRowLoaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Border { Child: Grid grid } row) return;
        var layer = grid.Children.OfType<Border>().Single(b => b.Classes.Contains("input-pulse-layer"));
        inputPulseRows[row] = layer;
        UpdateInputPulseRow(row, layer);
    }

    private void InputPulseRowUnloaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Border row && inputPulseRows.Remove(row, out var layer)) SetInputPulseRow(row, layer, false);
    }

    private void InputPulseRowContextChanged(object? sender, EventArgs e)
    {
        if (sender is Border row && inputPulseRows.TryGetValue(row, out var layer)) UpdateInputPulseRow(row, layer);
    }

    private void UpdateInputPulseRow(Border row, Border layer) => SetInputPulseRow(row, layer, InputPulseRunning &&
        row.DataContext is SidebarEntry { Chat: { } chat } entry && ReferenceEquals(entry.Model, inputPulseModel) &&
        inputPulseModel.NeedsInput(chat.Id));

    private void SetInputPulseRow(Border row, Border layer, bool pending)
    {
        layer.Background = pending ? inputPulseBrush : null;
        row.Classes.Set("input-pending", pending);
    }
}
