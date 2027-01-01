using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Footer rhythm: 16 DIP between independent visible groups (context meter,
// elastic status, runtime, profile, working folder, optional Review approval,
// model list), 6 DIP inside a group (model dividers kept), 12/7 padding, the
// original height, vertically centred, and no doubled gaps for absent fields.
public sealed class FooterGroupSpacingTests
{
    private const double Between = 16, Within = 6, PadX = 12, PadY = 7, Tolerance = .51;
    private const string LongStatus = "Connected to 127.0.0.1:51234 — agent ready for requests on this workspace";
    private const string RuntimeTip = "Agent runtime readiness, not model process activity";

    // Footer height measured headlessly before the spacing change (7 DIP vertical padding).
    private const double BaselineHeight = 34;

    public static TheoryData<double, int> Layouts => new()
    {
        { 1440, 0 }, { 1100, 0 }, { 800, 0 }, { 1440, 5 }, { 1440, -3 }, { 800, 3 },
    };

    [AvaloniaTheory]
    [MemberData(nameof(Layouts))]
    public void AllGroupsVisible(double width, int zoom) => Run(width, zoom, full: true, (window, footer) =>
    {
        var groups = Groups(footer);
        Assert.Equal(7, groups.Count);
        groups.RemoveAll(g => g.Box.Bounds.Width <= 0); // No room: listed in the status tooltip instead.
        AssertRhythm(window, footer, groups, width, zoom);
        AssertWithin(footer);
    });

    [AvaloniaTheory]
    [MemberData(nameof(Layouts))]
    public void OptionalFieldsHidden(double width, int zoom) => Run(width, zoom, full: false, (window, footer) =>
    {
        // Only the elastic status remains: no stray margins from absent fields.
        var groups = Groups(footer);
        Assert.Single(groups);
        var (status, _) = groups[0];
        var grid = (Grid)footer.Child!;
        Log($"FOOTERHIDDEN w={width} zoom={zoom} h={footer.Bounds.Height:0.##} padL={X(status, footer):0.##} " +
            $"padR={footer.Bounds.Width - X(status, footer) - status.Bounds.Width:0.##} padT={Y(grid, footer):0.##} statusW={status.Bounds.Width:0.##}");
        Assert.Equal(PadX, X(status, footer), Tolerance);
        Assert.Equal(footer.Bounds.Width - PadX, X(status, footer) + status.Bounds.Width, Tolerance);
        Assert.Equal(BaselineHeight, footer.Bounds.Height, 1);
        Assert.Equal(PadY, Y(grid, footer), Tolerance);
    });

    [AvaloniaFact]
    public void SomeOptionalFieldsHiddenKeepSingleGaps() => Run(1440, 0, full: true, (window, footer) =>
    {
        Control("Profile", footer).IsVisible = false;
        Control("Review", footer).IsVisible = false;
        Settle(window);
        var groups = Groups(footer);
        Assert.Equal(5, groups.Count);
        AssertRhythm(window, footer, groups, 1440, 0);
    });

    private static void AssertRhythm(MainWindow window, Border footer, List<(Control Box, string Name)> groups, double width, int zoom)
    {
        var grid = (Grid)footer.Child!;
        var report = new List<string>();
        for (var i = 1; i < groups.Count; i++)
        {
            var gap = X(groups[i].Box, footer) - (X(groups[i - 1].Box, footer) + groups[i - 1].Box.Bounds.Width);
            report.Add($"{groups[i - 1].Name}->{groups[i].Name}={gap:0.##}");
        }
        var first = X(groups[0].Box, footer);
        var last = groups[^1].Box;
        var right = footer.Bounds.Width - (X(last, footer) + last.Bounds.Width);
        var status = groups.Single(g => g.Name == "Status").Box;
        Log($"FOOTERGAPS w={width} zoom={zoom} footerW={footer.Bounds.Width:0.##} h={footer.Bounds.Height:0.##} " +
            $"padL={first:0.##} padR={right:0.##} padT={Y(grid, footer):0.##} statusW={status.Bounds.Width:0.##} {string.Join(' ', report)}");

        Assert.Equal(BaselineHeight, footer.Bounds.Height, 1);
        Assert.Equal(PadY, Y(grid, footer), Tolerance);
        Assert.Equal(PadX, first, Tolerance);
        Assert.True(status.Bounds.Width > 0, "status collapsed");
        Assert.Equal(PadX, right, Tolerance);
        for (var i = 1; i < groups.Count; i++)
        {
            var gap = X(groups[i].Box, footer) - (X(groups[i - 1].Box, footer) + groups[i - 1].Box.Bounds.Width);
            Assert.True(Math.Abs(gap - Between) <= Tolerance, string.Join(' ', report));
        }
        // Every group is vertically centred in the bar.
        foreach (var (box, name) in groups)
        {
            var centre = Y(box, footer) + box.Bounds.Height / 2;
            Assert.True(Math.Abs(centre - footer.Bounds.Height / 2) <= 1, $"{name} centre {centre:0.##}");
        }
    }

    private static void AssertWithin(Border footer)
    {
        var meter = Control("Context", footer);
        var parts = ((StackPanel)meter).Children.Where(c => c.IsVisible).ToList();
        var slots = Control("Models", footer).GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).ToList();
        var gaps = new List<double>();
        foreach (var run in new[] { parts, slots.Cast<Control>().ToList() })
            for (var i = 1; i < run.Count; i++)
                gaps.Add(X(run[i], footer) - (X(run[i - 1], footer) + run[i - 1].Bounds.Width));
        Log($"FOOTERWITHIN {string.Join(' ', gaps.Select(g => g.ToString("0.##")))}");
        Assert.Contains(slots, t => t.Text == "│"); // Divider preserved.
        Assert.All(gaps, g => Assert.True(Math.Abs(g - Within) <= Tolerance, string.Join(' ', gaps)));
    }

    private static List<(Control Box, string Name)> Groups(Border footer)
    {
        var names = new[] { "Context", "Status", "Runtime", "Profile", "Folder", "Review", "Models" };
        return names.Select(n => (Box: Control(n, footer), Name: n)).Where(g => g.Box.IsVisible).ToList();
    }

    private static Control Control(string name, Border footer)
    {
        var grid = (Grid)footer.Child!;
        int column = Array.IndexOf(new[] { "Context", "Status", "Runtime", "Profile", "Folder", "Review", "Models" }, name);
        return grid.Children.Single(c => Grid.GetColumn(c) == column);
    }

    // Measurements go to the diagnostics stream, and to a file when CERCANO_FOOTER_PROBE names one.
    private static void Log(string line)
    {
        TestContext.Current.SendDiagnosticMessage(line);
        if (Environment.GetEnvironmentVariable("CERCANO_FOOTER_PROBE") is { Length: > 0 } path)
            File.AppendAllText(path, line + Environment.NewLine);
    }

    private static double X(Visual v, Visual to) => v.TranslatePoint(new Point(0, 0), to)!.Value.X;
    private static double Y(Visual v, Visual to) => v.TranslatePoint(new Point(0, 0), to)!.Value.Y;

    private static void Run(double width, int zoom, bool full, Action<MainWindow, Border> test)
    {
        var model = new WorkspaceViewModel();
        model.ReportStatus(LongStatus);
        if (full)
        {
            SetField(model, "contextMeter", "▰▰▰▱▱▱▱▱");
            SetField(model, "contextUsed", "27.8k");
            SetField(model, "contextMax", "/ 128k");
            SetField(model, "modelSlots", (IReadOnlyList<ModelSlot>)
            [
                new(1, "Primary", "gpt-6-astra", true),
                new(2, "Secondary", "glm-4.5-air", false),
                new(3, "Local", "qwen3:8b", false),
            ]);
            Invoke(model, "FooterChanged");
        }
        var window = new MainWindow { DataContext = model, Width = width, Height = 860 };
        window.Show();
        try
        {
            Settle(window);
            for (var i = 0; i < Math.Abs(zoom); i++)
                Press(window, zoom > 0 ? PhysicalKey.Equal : PhysicalKey.Minus);
            var status = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == LongStatus);
            var footer = (Border)((Grid)status.Parent!).Parent!;
            if (full)
            {
                // Values the fixture cannot reach through a live agent are set on the controls.
                var runtime = (TextBlock)Control("Runtime", footer);
                Assert.Equal(RuntimeTip, ToolTip.GetTip(runtime));
                runtime.Text = "llama_server · ready";
                runtime.IsVisible = true;
                var profile = (TextBlock)Control("Profile", footer);
                profile.Text = "PLAN";
                profile.IsVisible = true;
                var folder = (TextBlock)Control("Folder", footer);
                folder.Text = "Folder · /Users/example/projects/cercano";
                folder.IsVisible = true;
                Control("Review", footer).IsVisible = true;
            }
            Settle(window);
            test(window, footer);
        }
        finally { window.Close(); }
    }

    private static void SetField(WorkspaceViewModel model, string name, object value) =>
        typeof(WorkspaceViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(model, value);

    private static void Invoke(WorkspaceViewModel model, string name) =>
        typeof(WorkspaceViewModel).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic, Type.EmptyTypes)!.Invoke(model, null);

    private static void Settle(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }

    private static void Press(MainWindow window, PhysicalKey key)
    {
        var primary = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        window.KeyPressQwerty(key, primary);
        window.KeyReleaseQwerty(key, primary);
        Settle(window);
    }
}
