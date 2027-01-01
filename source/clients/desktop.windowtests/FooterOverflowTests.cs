using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Footer overflow: with long model names, runtime, profile and folder at narrow
// widths and high zoom, every visible group must stay inside the footer's
// 12 DIP content box (no clipping past the right edge), long fields ellipsize,
// full values stay reachable by tooltip and automation name, height stays 34
// and the status and Review approval action stay visible. Groups that cannot
// fit even ellipsized collapse whole and are listed in the status tooltip.
public sealed class FooterOverflowTests
{
    private const double PadX = 12, PadY = 7, Between = 16, Within = 6, StatusFloor = 80, Tolerance = .51, BaselineHeight = 34;
    private const string Status = "Connected to 127.0.0.1:51234 — agent ready for requests on this workspace";
    private const string LongPrimary = "claude-opus-4-5-20251101-extended-thinking-preview";
    private const string LongSecondary = "qwen3-coder-30b-a3b-instruct-ud-q4_k_xl-gguf";
    private const string LongLocal = "deepseek-r1-distill-llama-70b-instruct-q8_0";
    private const string LongRuntime = "llama_server · loading model weights into unified memory";
    private const string LongProfile = "PLAN · autonomous-research-profile";
    private const string LongFolder = "Folder · /Users/example/projects/cercano/source/clients/desktop";
    private static readonly string[] Names = ["Context", "Status", "Runtime", "Profile", "Folder", "Review", "Models"];

    // width, zoom steps of 10% (10 = 200%, the maximum).
    public static TheoryData<double, int> Layouts => new()
    {
        { 1440, 0 }, { 1100, 0 }, { 800, 0 }, { 1440, 5 }, { 1100, 10 }, { 800, 5 }, { 800, 10 },
    };

    [AvaloniaTheory]
    [MemberData(nameof(Layouts))]
    public void LongFieldsStayInsideFooter(double width, int zoom) => Run(width, zoom, (window, footer) =>
    {
        var grid = (Grid)footer.Child!;
        var limit = footer.Bounds.Width - PadX;
        var report = new List<string>();
        foreach (var name in Names)
        {
            var c = Control(name, footer);
            if (!c.IsVisible) continue;
            var x = X(c, footer);
            report.Add($"{name}=[{x:0.#},{x + c.Bounds.Width:0.#}]w{c.Bounds.Width:0.#}");
        }
        Log($"FOOTEROVERFLOW w={width} zoom={zoom} footerW={footer.Bounds.Width:0.##} h={footer.Bounds.Height:0.##} " +
            $"gridW={grid.Bounds.Width:0.##} gridDesired={grid.DesiredSize.Width:0.##} {string.Join(' ', report)}");

        Assert.Equal(BaselineHeight, footer.Bounds.Height, 1);
        Assert.Equal(PadY, Y(grid, footer), Tolerance);
        foreach (var name in Names)
        {
            var c = Control(name, footer);
            if (!c.IsVisible || c.Bounds.Width <= 0) continue;
            Assert.True(X(c, footer) >= PadX - Tolerance, $"{name} starts left of padding: {string.Join(' ', report)}");
            Assert.True(X(c, footer) + c.Bounds.Width <= limit + Tolerance, $"{name} clipped: {string.Join(' ', report)}");
            var centre = Y(c, footer) + c.Bounds.Height / 2;
            Assert.True(Math.Abs(centre - footer.Bounds.Height / 2) <= 1, $"{name} centre {centre:0.##}");
        }
        AssertGaps(footer);
        var models = Control("Models", footer);
        if (models.Bounds.Width > 0)
        {
            var texts = models.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).ToList();
            Assert.Equal(8, texts.Count); // Three numbers, three names, two dividers.
            for (var i = 0; i < texts.Count; i++)
            {
                Assert.True(texts[i].Bounds.Width > 0, $"model text '{texts[i].Text}' has no room");
                Assert.True(X(texts[i], footer) + texts[i].Bounds.Width <= limit + Tolerance, $"model text '{texts[i].Text}' clipped");
                if (i > 0) Assert.Equal(Within, X(texts[i], footer) - X(texts[i - 1], footer) - texts[i - 1].Bounds.Width, Tolerance);
            }
        }

        // The action stays visible, at full width and on top.
        var review = (Button)Control("Review", footer);
        Assert.True(review.IsEffectivelyVisible);
        Assert.True(review.Bounds.Width + review.Margin.Left >= review.DesiredSize.Width - Tolerance, $"review squeezed {review.Bounds.Width:0.##}");
        var hit = window.InputHitTest(review.TranslatePoint(new Point(review.Bounds.Width / 2, review.Bounds.Height / 2), window)!.Value) as Visual;
        Assert.True(hit == review || hit?.FindAncestorOfType<Button>() == review, $"review covered by {hit}");
        Assert.True(Control("Status", footer).Bounds.Width >= StatusFloor - Tolerance, "status collapsed");

        // Collapsed groups are named in the status tooltip; shown groups are not.
        var tip = (string)ToolTip.GetTip(Control("Status", footer))!;
        Assert.StartsWith(Status, tip);
        foreach (var (name, full) in new[] { ("Context", "27.8k / 128k"), ("Runtime", LongRuntime), ("Profile", LongProfile),
                     ("Folder", LongFolder), ("Models", LongPrimary), ("Models", LongSecondary), ("Models", LongLocal) })
            Assert.Equal(Control(name, footer).Bounds.Width <= 0, tip.Contains(full));
        if (footer.Bounds.Width >= 1100) Assert.Equal(Status, tip);
    });

    [AvaloniaTheory]
    [MemberData(nameof(Layouts))]
    public void HiddenOptionalGroupsLeaveNoGap(double width, int zoom) => Run(width, zoom, (window, footer) =>
    {
        foreach (var name in new[] { "Runtime", "Profile", "Folder" }) Control(name, footer).IsVisible = false;
        Settle(window);
        AssertGaps(footer);
        Control("Review", footer).IsVisible = false;
        Control("Models", footer).IsVisible = false;
        Settle(window);
        AssertGaps(footer);
        Assert.True(Control("Context", footer).Bounds.Width > 0);
        Assert.Equal(Status, ToolTip.GetTip(Control("Status", footer)));
    });

    // A label that grows after layout takes its room back from its neighbours.
    [AvaloniaFact]
    public void ChangedLabelsAreLaidOutAgain() => Run(1440, 0, (window, footer) =>
    {
        var profile = (TextBlock)Control("Profile", footer);
        var wide = profile.Bounds.Width;
        profile.Text = "PLAN";
        Settle(window);
        Assert.True(profile.Bounds.Width < wide);
        Assert.False(profile.TextLayout.TextLines[0].HasCollapsed);
        AssertGaps(footer);
        profile.Text = LongProfile;
        Settle(window);
        Assert.Equal(wide, profile.Bounds.Width, Tolerance);
        AssertGaps(footer);
    });

    [AvaloniaTheory]
    [MemberData(nameof(Layouts))]
    public void LongFieldsEllipsizeWithFullValuesAccessible(double width, int zoom) => Run(width, zoom, (window, footer) =>
    {
        foreach (var (name, full) in new[] { ("Runtime", LongRuntime), ("Profile", LongProfile), ("Folder", LongFolder) })
        {
            var t = (TextBlock)Control(name, footer);
            Assert.Equal(TextTrimming.CharacterEllipsis, t.TextTrimming);
            Assert.Equal(TextWrapping.NoWrap, t.TextWrapping);
            Assert.Equal(full, t.Text);
            Assert.Equal(full, AutomationProperties.GetName(t));
            Assert.StartsWith(full, (string)ToolTip.GetTip(t)!);
            if (t.Bounds.Width > 0) Assert.True(t.TextLayout.TextLines[0].HasCollapsed, $"{name} is cut without an ellipsis");
        }
        var models = Control("Models", footer).GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.Text is LongPrimary or LongSecondary or LongLocal).ToList();
        Assert.Equal(3, models.Count);
        foreach (var t in models)
        {
            Assert.Equal(TextTrimming.CharacterEllipsis, t.TextTrimming);
            Assert.Equal(TextWrapping.NoWrap, t.TextWrapping);
            if (Control("Models", footer).Bounds.Width > 0)
                Assert.True(t.TextLayout.TextLines[0].HasCollapsed, $"{t.Text} is cut without an ellipsis");
            var chip = t.FindAncestorOfType<DockPanel>()!;
            Assert.Contains(t.Text!, ToolTip.GetTip(chip) as string);
            Assert.Contains(t.Text!, AutomationProperties.GetName(chip));
        }
    });

    // 12 at both ends and 16 between the groups that are shown.
    private static void AssertGaps(Border footer)
    {
        var shown = Names.Select(n => Control(n, footer)).Where(c => c.IsVisible && c.Bounds.Width > 0).ToList();
        Assert.Equal(PadX, X(shown[0], footer), Tolerance);
        for (var i = 1; i < shown.Count; i++)
            Assert.Equal(Between, X(shown[i], footer) - X(shown[i - 1], footer) - shown[i - 1].Bounds.Width, Tolerance);
        Assert.Equal(footer.Bounds.Width - PadX, X(shown[^1], footer) + shown[^1].Bounds.Width, Tolerance);
    }

    private static Control Control(string name, Border footer)
    {
        var grid = (Grid)footer.Child!;
        var column = Array.IndexOf(Names, name);
        return grid.Children.Single(c => Grid.GetColumn(c) == column);
    }

    private static void Log(string line)
    {
        TestContext.Current.SendDiagnosticMessage(line);
        if (Environment.GetEnvironmentVariable("CERCANO_FOOTER_PROBE") is { Length: > 0 } path)
            File.AppendAllText(path, line + Environment.NewLine);
    }

    private static double X(Visual v, Visual to) => v.TranslatePoint(new Point(0, 0), to)!.Value.X;
    private static double Y(Visual v, Visual to) => v.TranslatePoint(new Point(0, 0), to)!.Value.Y;

    private static void Run(double width, int zoom, Action<MainWindow, Border> test)
    {
        var model = new WorkspaceViewModel();
        model.ReportStatus(Status);
        SetField(model, "contextMeter", "▰▰▰▱▱▱▱▱");
        SetField(model, "contextUsed", "27.8k");
        SetField(model, "contextMax", "/ 128k");
        SetField(model, "modelSlots", (IReadOnlyList<ModelSlot>)
        [
            new(1, "Primary", LongPrimary, true),
            new(2, "Secondary", LongSecondary, false),
            new(3, "Local", LongLocal, false),
        ]);
        typeof(WorkspaceViewModel).GetMethod("FooterChanged", BindingFlags.Instance | BindingFlags.NonPublic, Type.EmptyTypes)!
            .Invoke(model, null);
        var window = new MainWindow { DataContext = model, Width = width, Height = 860 };
        window.Show();
        try
        {
            Settle(window);
            for (var i = 0; i < zoom; i++) Press(window, PhysicalKey.Equal);
            var status = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == Status);
            var footer = (Border)((Grid)status.Parent!).Parent!;
            // Values a fixture cannot reach through a live agent are set on the controls.
            var runtime = (TextBlock)Control("Runtime", footer);
            runtime.Text = LongRuntime; runtime.IsVisible = true;
            var profile = (TextBlock)Control("Profile", footer);
            profile.Text = LongProfile; profile.IsVisible = true;
            var folder = (TextBlock)Control("Folder", footer);
            folder.Text = LongFolder; folder.IsVisible = true;
            Control("Review", footer).IsVisible = true;
            Settle(window);
            test(window, footer);
        }
        finally { window.Close(); }
    }

    private static void SetField(WorkspaceViewModel model, string name, object value) =>
        typeof(WorkspaceViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(model, value);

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
