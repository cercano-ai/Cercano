using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using System.Text.Json.Nodes;
using Avalonia.VisualTree;
using Google.Protobuf;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class ToolPromptWindowTests
{
    private const string Reason = "We should decide how to stage the compatibility checks and roll out the migration before changing the current configuration loader.";
    private const string Args = "{ \"reason\": \"" + Reason + "\", \"effort\": \"config-migration\" }";
    private const string Disclosure = "Synthetic permission disclosure.";

    private const string PlanApprovalArgs = """{"summary":"Stage the migration safely.","effort":"config-migration","spec_path":"efforts/config-migration/spec.md","plan_path":"efforts/config-migration/plan.md"}""";
    private const string AutonomousArgs = """{"summary":"Stage the migration safely.","effort":"config-migration","spec_path":"efforts/config-migration/spec.md","plan_path":"efforts/config-migration/plan.md","reason":"The scope is well understood.","goal":"Migrate the configuration loader.","done_when":["Compatibility tests pass."],"constraints":["Preserve existing defaults."],"review_points":["Check fallback behavior."]}""";

    [AvaloniaTheory]
    [InlineData("request_plan_approval", PlanApprovalArgs, "Approve this plan and leave plan mode?")]
    [InlineData("request_autonomous_execution", AutonomousArgs, "Run the approved plan autonomously?")]
    public Task RawApprovalRequestShowsNativeReview(string tool, string args, string heading) =>
        WithPrompt(tool, args, false, (_, _, window) =>
        {
            var current = VisibleText(window).Where(t => t.Text?.StartsWith("Allow Cercano to ") == true || t.Text?.Contains(args) == true);
            Assert.True(VisibleText(window).Any(t => t.Text == heading),
                "Expected native approval heading; rendered: " + string.Join(" | ", current.Select(t => t.Text)));
        }, disclosure: "");

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ReviewShowsAllFieldsAndRoutesExactDecision(bool autonomous, bool allow) =>
        WithPrompt(autonomous ? "request_autonomous_execution" : "request_plan_approval",
            autonomous ? AutonomousArgs : PlanApprovalArgs, false, (fixture, chat, window) =>
        {
            var history = window.FindControl<MainChatHistoryView>("MainHistory")!;
            var heading = Text(window, autonomous ? "Run the approved plan autonomously?" : "Approve this plan and leave plan mode?");
            var review = heading.FindAncestorOfType<ApprovalReviewView>()!;
            Assert.Same(history, review.FindAncestorOfType<ScrollViewer>());
            Assert.Empty(review.GetVisualDescendants().OfType<ScrollViewer>());
            Assert.Equal(FontWeight.SemiBold, heading.FontWeight);
            Assert.NotNull(heading.Foreground);
            List<string> expected = ["Stage the migration safely.", "config-migration", "efforts/config-migration/spec.md", "efforts/config-migration/plan.md"];
            if (autonomous) expected.AddRange(["The scope is well understood.", "Migrate the configuration loader.",
                "Completion criteria", "Compatibility tests pass.", "Constraints", "Preserve existing defaults.",
                "Review points", "Check fallback behavior.",
                "Tool permissions still apply. If you choose Not now, the plan stays approved and this turn ends."]);
            else expected.Add("In Git, approval commits only the spec and plan on the current branch. If the commit fails, you stay in plan mode. Outside Git, no commit is made.");
            foreach (var value in expected)
                Assert.Equal(TextWrapping.Wrap, Assert.IsType<SelectableTextBlock>(Text(window, value)).TextWrapping);
            Assert.Equal(autonomous ? 3 : 0, VisibleText(window).Count(t => t.Text == "•"));
            Assert.Empty(review.GetVisualDescendants().OfType<ToggleButton>());
            var toolLabel = autonomous ? "Request autonomous execution" : "Request plan approval";
            var duplicates = VisibleText(window).Select(t => t.Text).Where(text =>
                text?.Contains(fixture.ToolName) == true ||
                text?.Contains(toolLabel, StringComparison.OrdinalIgnoreCase) == true ||
                text == fixture.RawArgs || text == "Tool permission requested.");
            Assert.Empty(duplicates);
            Assert.Empty(fixture.Decisions);

            if (allow && Environment.GetEnvironmentVariable("CERCANO_CAPTURE_VISUALS") == "1")
                VisualCaptureTests.Save(window, autonomous ? "/tmp/cercano-autonomous-approval.png" : "/tmp/cercano-plan-approval.png");

            var action = Button(window, (autonomous, allow) switch
            {
                (true, true) => "Start autonomous run", (true, false) => "Not now",
                (false, true) => "Approve plan", _ => "Keep planning"
            });
            var stale = action.Command!;
            Click(window, action);
            Assert.Equal((chat, "tool-1", "prompt-1", allow, fixture.Proof), Assert.Single(fixture.Decisions));
            stale.Execute(null);
            Assert.Single(fixture.Decisions);
            window.UpdateLayout();
            Assert.Empty(window.GetVisualDescendants().OfType<ApprovalReviewView>());
        }, disclosure: "");

    [AvaloniaFact]
    public Task LongReviewScrollsInChatWithFixedActionsAndExtraFields() =>
        WithPrompt("request_autonomous_execution", LongBrief(), false, (_, _, window) =>
        {
            var history = window.FindControl<MainChatHistoryView>("MainHistory")!;
            var review = Assert.Single(history.GetVisualDescendants().OfType<ApprovalReviewView>());
            var heading = Text(window, "Run the approved plan autonomously?");
            var toggle = Assert.Single(review.GetVisualDescendants().OfType<ToggleButton>());
            var start = Button(window, "Start autonomous run");
            var decline = Button(window, "Not now");
            var startPosition = start.TranslatePoint(default, window);
            var declinePosition = decline.TranslatePoint(default, window);
            var offset = history.Offset.Y;
            var last = Text(window, "Final review point remains available.");
            double Y(Control control) => control.TranslatePoint(default, history)!.Value.Y;
            Assert.InRange(Y(heading), 0, 100);
            Assert.True(Y(last) > history.Viewport.Height);
            Assert.DoesNotContain(VisibleText(window), t => t.Text?.Contains("future_field") == true);
            history.Offset = new Vector(0, offset + history.Viewport.Height / 2);
            window.UpdateLayout();
            Assert.True(Y(heading) < 0);
            history.Offset = new Vector(0, history.Extent.Height - history.Viewport.Height);
            window.UpdateLayout();
            Assert.True(history.Offset.Y > offset);
            Assert.InRange(Y(last) + last.Bounds.Height, 0, history.Viewport.Height);
            Assert.Equal(startPosition, start.TranslatePoint(default, window));
            Assert.Equal(declinePosition, decline.TranslatePoint(default, window));
            Click(window, toggle);
            window.UpdateLayout();
            var extra = Assert.Single(VisibleText(window), t => t.Text?.Contains("future_field") == true);
            Assert.Equal("{\n  \"future_field\":{\"text\":\"Preserve this extra\"}\n}", extra.Text);
            Assert.InRange(Y(extra) + extra.Bounds.Height, 0, history.Viewport.Height);
            Assert.Equal(startPosition, start.TranslatePoint(default, window));
            Assert.Equal(declinePosition, decline.TranslatePoint(default, window));
        }, disclosure: "");

    [AvaloniaTheory]
    [InlineData("request_plan_approval", "{\"summary\":false,\"effort\":\"a\"}", false)]
    [InlineData("request_autonomous_execution", "{\"goal\":\"A\",\"Goal\":\"B\"}", false)]
    [InlineData("request_autonomous_execution", "{\"goal\":\"A\",\"constraints\":[42]}", false)]
    [InlineData("request_plan_approval", PlanApprovalArgs, true)]
    public Task UnsafeReviewRetainsRawFallback(string tool, string args, bool destructive) =>
        WithPrompt(tool, args, destructive, (_, _, window) =>
        {
            Text(window, (destructive ? "Destructive action · " : "") + (tool == "request_plan_approval"
                ? "Allow Cercano to leave plan mode with this plan approved?" : "Allow Cercano to run the approved plan autonomously?"));
            Text(window, Disclosure + "\n" + args);
            Button(window, "Allow once");
            Assert.Empty(window.GetVisualDescendants().OfType<ApprovalReviewView>());
        });

    [AvaloniaFact]
    public Task ReviewAndItsActionsStayWithTheOriginatingChat() =>
        WithPrompt("request_plan_approval", PlanApprovalArgs, false, (fixture, _, window) =>
        {
            var model = Assert.IsType<WorkspaceViewModel>(window.DataContext);
            var origin = model.Selected;
            var action = Button(window, "Approve plan");
            var command = action.Command!;
            model.Selected = new("another-chat", "Another chat", "", "");
            window.UpdateLayout();
            Assert.Empty(window.GetVisualDescendants().OfType<ApprovalReviewView>());
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, "Approve plan"));
            command.Execute(null);
            Assert.Empty(fixture.Decisions);
            model.Selected = origin;
            window.UpdateLayout();
            Text(window, "Approve this plan and leave plan mode?");
            Button(window, "Approve plan");
        }, disclosure: "");

    // Approved design B: tinted orange outline at rest; solid orange with dark text on hover.
    [AvaloniaTheory]
    [InlineData(true, "cr4k3r_j4x")]
    [InlineData(false, "cr4k3r_j4x")]
    [InlineData(true, "daylight")]
    [InlineData(false, "daylight")]
    public Task ReviewApproveHoverGoesSolidAndLeaveRestoresTint(bool autonomous, string theme) =>
        WithPrompt(autonomous ? "request_autonomous_execution" : "request_plan_approval",
            autonomous ? AutonomousArgs : PlanApprovalArgs, false, (fixture, _, window) =>
        {
            Palette.Apply(window, theme);
            window.UpdateLayout();
            var approve = Button(window, autonomous ? "Start autonomous run" : "Approve plan");
            var decline = Button(window, autonomous ? "Not now" : "Keep planning");
            Assert.Contains("action-primary", approve.Classes);
            Assert.Contains("action-secondary", decline.Classes);
            Assert.Equal(autonomous, approve.Classes.Contains("run"));
            Assert.False(approve.IsDefault);
            var play = approve.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single(p => p.Name == "PART_Play");
            Assert.Equal(autonomous, play.IsVisible);
            Assert.DoesNotContain(decline.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>(), p => p.IsVisible);
            var orange = Brush(window, "Orange");
            var deep = Brush(window, "ApproveHoverInk");
            var solid = Brush(window, "ApproveHover");
            // Both default themes hover to the same solid orange with dark ink (daylight's Orange is brown).
            Assert.Equal(Color.Parse("#EA8212"), solid);
            Assert.Equal(Color.Parse("#1A1A1A"), deep);
            var restBox = approve.Bounds;
            var declineBox = decline.TranslatePoint(default, window);

            window.MouseMove(new Point(5, 5));
            window.UpdateLayout();
            var rest = Frame(window);
            AssertRest();
            var restText = TextPixel(rest, window, approve);

            Hover(window, approve);
            Assert.True(approve.IsPointerOver);
            Assert.Equal(deep, SolidColor(approve.Foreground));
            if (autonomous)
            {
                Assert.Equal(deep, SolidColor(play.Fill));
                Assert.Equal(deep, SolidColor(play.Stroke));
            }
            var hover = Frame(window);
            Assert.Equal(solid, hover.At(Inside(window, approve)));
            Assert.Equal(solid, SolidColor(approve.BorderBrush));
            Assert.Equal(restBox.Size, approve.Bounds.Size);
            Assert.Equal(declineBox, decline.TranslatePoint(default, window));
            Assert.NotEqual(restText, TextPixel(hover, window, approve));

            window.MouseMove(new Point(5, 5));
            window.UpdateLayout();
            Assert.False(approve.IsPointerOver);
            AssertRest();
            Assert.Equal(rest.At(Inside(window, approve)), Frame(window).At(Inside(window, approve)));

            Hover(window, decline);
            Assert.Equal(Brush(window, "Strong"), SolidColor(decline.Foreground));
            Assert.Equal(orange, SolidColor(approve.Foreground));
            window.MouseMove(new Point(5, 5));
            window.UpdateLayout();
            Assert.Equal(Brush(window, "Body"), SolidColor(decline.Foreground));
            Assert.Empty(fixture.Decisions);

            if (autonomous && Directory.Exists(MockupDir))
                SaveSideBySide(window, approve, decline, Path.Combine(MockupDir,
                    theme == "daylight" ? "autonomy-buttons-b-actual-daylight.png" : "autonomy-buttons-b-actual.png"));

            void AssertRest()
            {
                Assert.Equal(orange, SolidColor(approve.Foreground));
                Assert.Equal(orange, SolidColor(approve.BorderBrush));
                var tint = Frame(window).At(Inside(window, approve));
                Assert.NotEqual(orange, tint);
                Assert.NotEqual(Frame(window).At(new Point(declineBox!.Value.X - 4, declineBox.Value.Y + 2)), tint);
                if (autonomous)
                {
                    Assert.Equal(orange, SolidColor(play.Stroke));
                    Assert.Equal(Colors.Transparent, SolidColor(play.Fill));
                }
            }
        }, disclosure: "");

    [AvaloniaFact]
    public Task ReviewDecisionButtonsShowKeyboardFocusAndDisabledStates() =>
        WithPrompt("request_autonomous_execution", AutonomousArgs, false, (fixture, _, window) =>
        {
            var approve = Button(window, "Start autonomous run");
            var decline = Button(window, "Not now");
            foreach (var button in new[] { decline, approve })
            {
                var ring = button.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Focus");
                Assert.True(button.Focus(NavigationMethod.Tab));
                window.UpdateLayout();
                Assert.Equal(Brush(window, "Gold"), SolidColor(ring.BorderBrush));
            }
            Assert.Empty(fixture.Decisions);
            approve.IsEnabled = false;
            window.UpdateLayout();
            Assert.Equal(0.7, approve.Opacity, 3);
            Hover(window, approve);
            Assert.Equal(Brush(window, "Orange"), SolidColor(approve.Foreground));
            Click(window, approve);
            Assert.Empty(fixture.Decisions);
        }, disclosure: "");

    // suggest_plan uses the same decision row and design B (without the run glyph).
    [AvaloniaTheory]
    [InlineData("cr4k3r_j4x")]
    [InlineData("daylight")]
    public Task PlanModePromptUsesReviewDecisionStyle(string theme) =>
        WithPrompt("suggest_plan", Args, false, (fixture, chat, window) =>
        {
            Palette.Apply(window, theme);
            window.UpdateLayout();
            var approve = Button(window, "Enter plan mode");
            var decline = Button(window, "Deny");
            var orange = Brush(window, "Orange");
            var solid = Brush(window, "ApproveHover");
            var ink = Brush(window, "ApproveHoverInk");
            window.MouseMove(new Point(5, 5));
            window.UpdateLayout();
            var rest = Frame(window);
            var tint = rest.At(Inside(window, approve));
            var declineFill = rest.At(Inside(window, decline));
            var declineOrigin = decline.TranslatePoint(default, window)!.Value;
            var page = rest.At(new Point(declineOrigin.X - 4, declineOrigin.Y + 2));
            var probe = $"[{theme}] approve fg={approve.Foreground} border={approve.BorderBrush} fill={tint}; " +
                $"decline fg={decline.Foreground} fill={declineFill} page={page}";
            Assert.True(approve.Classes.Contains("action-primary") && decline.Classes.Contains("action-secondary"), probe);
            Assert.DoesNotContain("run", approve.Classes);
            Assert.False(approve.IsDefault);
            Assert.False(decline.IsDefault);
            Assert.False(approve.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single(p => p.Name == "PART_Play").IsVisible);
            Assert.Equal(orange, SolidColor(approve.Foreground));
            Assert.Equal(orange, SolidColor(approve.BorderBrush));
            Assert.NotEqual(orange, tint);
            Assert.NotEqual(page, tint);
            Assert.Equal(page, declineFill); // neutral transparent secondary
            Assert.Equal(Brush(window, "Body"), SolidColor(decline.Foreground));

            Hover(window, approve);
            Assert.Equal(ink, SolidColor(approve.Foreground));
            Assert.Equal(solid, Frame(window).At(Inside(window, approve)));
            window.MouseMove(new Point(5, 5));
            window.UpdateLayout();
            Assert.Equal(orange, SolidColor(approve.Foreground));
            Assert.Equal(tint, Frame(window).At(Inside(window, approve)));

            Hover(window, decline);
            Assert.Equal(Brush(window, "Strong"), SolidColor(decline.Foreground));
            window.MouseMove(new Point(5, 5));
            window.UpdateLayout();
            Assert.Equal(Brush(window, "Body"), SolidColor(decline.Foreground));

            Assert.True(approve.Focus(NavigationMethod.Tab));
            window.UpdateLayout();
            Assert.Equal(Brush(window, "Gold"), SolidColor(approve.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Focus").BorderBrush));
            Assert.Empty(fixture.Decisions);
        });

    [AvaloniaTheory]
    [InlineData("request_plan_approval", PlanApprovalArgs, true)]
    [InlineData("suggest_plan", Args, true)]
    [InlineData("suggest_plan", "opaque prompt", false)]
    [InlineData("other_tool", Args, false)]
    public Task GenericAndDestructivePromptsUseSharedActionStyles(string tool, string args, bool destructive) =>
        WithPrompt(tool, args, destructive, (fixture, _, window) =>
        {
            var allow = Button(window, "Allow once");
            var deny = Button(window, "Deny");
            Assert.False(allow.IsDefault);
            Assert.DoesNotContain("run", allow.Classes);
            foreach (var theme in new[] { "cr4k3r_j4x", "daylight" })
            {
                Palette.Apply(window, theme);
                window.UpdateLayout();
                ActionButtonProbe.Check(window, allow, destructive ? "action-danger" : "action-primary");
                ActionButtonProbe.Check(window, deny, "action-secondary");
            }
            Assert.Empty(fixture.Decisions);
        });

    [AvaloniaFact]
    public Task NarrowWindowKeepsReviewDecisionsVisibleAndClickable() =>
        WithPrompt("request_autonomous_execution", AutonomousArgs, false, (fixture, chat, window) =>
        {
            window.Width = window.MinWidth; // narrowest supported window
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var approve = Button(window, "Start autonomous run");
            var decline = Button(window, "Not now");
            foreach (var button in new[] { approve, decline })
            {
                var origin = button.TranslatePoint(default, window)!.Value;
                Assert.InRange(origin.X + button.Bounds.Width, 0, window.Bounds.Width);
                Assert.True(button.Bounds.Height >= 32);
            }
            Click(window, approve);
            Assert.Equal((chat, "tool-1", "prompt-1", true, fixture.Proof), Assert.Single(fixture.Decisions));
        }, disclosure: "");

    private static readonly string MockupDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "mockups"));

    private static void Hover(MainWindow window, Control control)
    {
        window.MouseMove(Inside(window, control));
        window.UpdateLayout();
    }

    // A point inside the button fill, away from the label, glyph and border.
    private static Point Inside(MainWindow window, Control control) =>
        control.TranslatePoint(new Point(control.Bounds.Width - 5, control.Bounds.Height / 2), window)!.Value;

    private static Color Brush(MainWindow window, string key) =>
        window.TryFindResource(key, window.ActualThemeVariant, out var value) && value is ISolidColorBrush b
            ? b.Color : throw new Xunit.Sdk.XunitException($"missing brush {key}");

    private static Color SolidColor(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    // The brightest/most saturated label pixel differs between orange-on-tint and dark-on-orange.
    private static Color TextPixel(PixelGrid frame, MainWindow window, Control control)
    {
        var origin = control.TranslatePoint(default, window)!.Value;
        var counts = new Dictionary<Color, int>();
        for (var y = origin.Y + 4; y < origin.Y + control.Bounds.Height - 4; y += 1)
            for (var x = origin.X + 8; x < origin.X + control.Bounds.Width - 8; x += 1)
            {
                var c = frame.At(new Point(x, y));
                counts[c] = counts.GetValueOrDefault(c) + 1;
            }
        return counts.OrderByDescending(p => p.Value).Skip(1).First().Key;
    }

    private sealed record PixelGrid(byte[] Data, int Width, int Height, int Stride, double Scale, bool Bgra)
    {
        public Color At(Point p)
        {
            var (x, y) = ((int)(p.X * Scale), (int)(p.Y * Scale));
            var i = y * Stride + x * 4;
            return Bgra ? Color.FromRgb(Data[i + 2], Data[i + 1], Data[i]) : Color.FromRgb(Data[i], Data[i + 1], Data[i + 2]);
        }
    }

    private static PixelGrid Frame(MainWindow window)
    {
        window.UpdateLayout();
        using var frame = window.CaptureRenderedFrame()!;
        using var buffer = frame.Lock();
        var bgra = buffer.Format == Avalonia.Platform.PixelFormat.Bgra8888;
        Assert.True(bgra || buffer.Format == Avalonia.Platform.PixelFormat.Rgba8888, $"format {buffer.Format}");
        var data = new byte[buffer.RowBytes * buffer.Size.Height];
        System.Runtime.InteropServices.Marshal.Copy(buffer.Address, data, 0, data.Length);
        return new(data, buffer.Size.Width, buffer.Size.Height, buffer.RowBytes, buffer.Size.Width / frame.Size.Width, bgra);
    }

    // Crops the decision row at rest and on hover and places them side by side.
    private static void SaveSideBySide(MainWindow window, Control approve, Control decline, string path)
    {
        var left = decline.TranslatePoint(default, window)!.Value;
        var right = approve.TranslatePoint(new Point(approve.Bounds.Width, approve.Bounds.Height), window)!.Value;
        var crop = new Rect(left.X - 16, left.Y - 16, right.X - left.X + 32, right.Y - left.Y + 32);
        window.MouseMove(new Point(5, 5));
        var rest = Frame(window);
        Hover(window, approve);
        var hover = Frame(window);
        window.MouseMove(new Point(5, 5));
        window.UpdateLayout();
        var (x0, y0) = ((int)(crop.X * rest.Scale), (int)(crop.Y * rest.Scale));
        var (w, h) = ((int)(crop.Width * rest.Scale), (int)(crop.Height * rest.Scale));
        const int gap = 24;
        using var output = new Avalonia.Media.Imaging.WriteableBitmap(new PixelSize(w * 2 + gap, h), new Vector(96, 96),
            rest.Bgra ? Avalonia.Platform.PixelFormat.Bgra8888 : Avalonia.Platform.PixelFormat.Rgba8888, Avalonia.Platform.AlphaFormat.Premul);
        using (var target = output.Lock())
        {
            var row = new byte[target.RowBytes];
            for (var y = 0; y < h; y++)
            {
                Array.Fill(row, (byte)0x12);
                for (var i = 3; i < row.Length; i += 4) row[i] = 0xFF;
                Array.Copy(rest.Data, (y0 + y) * rest.Stride + x0 * 4, row, 0, w * 4);
                Array.Copy(hover.Data, (y0 + y) * hover.Stride + x0 * 4, row, (w + gap) * 4, w * 4);
                System.Runtime.InteropServices.Marshal.Copy(row, 0, target.Address + y * target.RowBytes, row.Length);
            }
        }
        output.Save(path, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    private static string LongBrief()
    {
        var brief = JsonNode.Parse(AutonomousArgs)!.AsObject();
        brief["summary"] = string.Join('\n', Enumerable.Repeat("A long plan summary, with concrete context for reviewing the migration.", 60));
        brief["review_points"] = new JsonArray("Check fallback behavior.", "Final review point remains available.");
        brief["future_field"] = JsonNode.Parse("""{"text":"Preserve this extra"}""");
        return brief.ToJsonString();
    }

    private static void Click(MainWindow window, Control button)
    {
        var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
        Assert.NotNull(center);
        window.MouseDown(center.Value, MouseButton.Left);
        window.MouseUp(center.Value, MouseButton.Left);
    }

    [AvaloniaFact]
    public Task MinimalPlanRequestHasNoDuplicateArguments() =>
        WithPrompt("suggest_plan", "{\"reason\":\"Stage rollout\",\"effort\":\"migration\"}", false,
            (_, _, window) =>
            {
                Text(window, "Reason:");
                Text(window, "Stage rollout");
                Text(window, "Effort: migration");
                AssertNoDisclosure(window);
                Assert.DoesNotContain(VisibleText(window), t => t.Text?.Contains("\"reason\"") == true);
            }, disclosure: "");

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task CompletePlanRequestShowsScopedApprovalWithoutDuplicateDetails(bool allow) =>
        WithPrompt("suggest_plan", Args, false, (fixture, chat, window) =>
        {
            var heading = Text(window, "Enter plan mode?");
            var reason = Text(window, Reason);
            Assert.NotEqual(heading.FontFamily, reason.FontFamily);
            Assert.Equal(TextWrapping.Wrap, reason.TextWrapping);
            Assert.InRange(reason.Bounds.Width, 1, 520);
            Assert.True(reason.Bounds.Height > reason.FontSize * 1.5);
            Text(window, "Effort: config-migration");
            Text(window, "Draft the spec and plan only. Implementation needs separate approval.");
            Text(window, Disclosure);
            Assert.DoesNotContain(VisibleText(window), t => t.Text == Args);
            var approve = Button(window, "Enter plan mode");
            Assert.False(approve.IsDefault);
            Assert.Empty(fixture.Decisions);

            AssertNoDisclosure(window);

            var action = allow ? approve : Button(window, "Deny");
            var staleCommand = Assert.IsAssignableFrom<System.Windows.Input.ICommand>(action.Command);
            var center = action.TranslatePoint(new Point(action.Bounds.Width / 2, action.Bounds.Height / 2), window);
            Assert.NotNull(center);
            window.MouseDown(center.Value, MouseButton.Left);
            window.MouseUp(center.Value, MouseButton.Left);
            Assert.Equal((chat, "tool-1", "prompt-1", allow, fixture.Proof), Assert.Single(fixture.Decisions));
            staleCommand.Execute(null);
            Assert.Single(fixture.Decisions);
        });

    [AvaloniaFact]
    public Task PlanRequestMayOmitEffort() => WithPrompt("suggest_plan", "{\"reason\":\"Requested a plan\"}", false,
        (fixture, _, window) =>
        {
            Text(window, "Enter plan mode?");
            Text(window, "Requested a plan");
            AssertNoDisclosure(window);
            Assert.DoesNotContain(VisibleText(window), t => t.Text?.StartsWith("Effort:") == true);
            Assert.Empty(fixture.Decisions);
        });

    [AvaloniaTheory]
    [InlineData("suggest_plan", "opaque prompt", false)]
    [InlineData("suggest_plan", "{\"reason\":\"valid prefix\"", false)]
    [InlineData("suggest_plan", "[]", false)]
    [InlineData("suggest_plan", "{\"effort\":\"config-migration\"}", false)]
    [InlineData("suggest_plan", "{\"reason\":\" \"}", false)]
    [InlineData("suggest_plan", "{\"reason\":null}", false)]
    [InlineData("suggest_plan", "{\"reason\":\"\\uD800\"}", false)]
    [InlineData("suggest_plan", "{\"reason\":\"plan\",\"effort\":42}", false)]
    [InlineData("suggest_plan", "{\"reason\":\"plan\",\"effort\":\"../other\"}", false)]
    [InlineData("suggest_plan", "{\"reason\":\"plan\",\"Reason\":\"other\"}", false)]
    [InlineData("suggest_plan", "{\"reason\":\"plan\",\"reason\":\"other\"}", false)]
    [InlineData("suggest_plan", "{\"reason\":\"truncated…\"}", false)]
    [InlineData("suggest_plan", "{\"reason\":\"looks safe\\u202e\"}", false)]
    [InlineData("suggest_plan", Args, true)]
    [InlineData("plan_experiment", "{\"package\":\".\",\"test\":\"TestRollout\"}", false)]
    public Task OtherRequestsKeepFullDetailsVisible(string tool, string args, bool destructive) =>
        WithPrompt(tool, args, destructive, (fixture, _, window) =>
        {
            var risk = destructive ? "Destructive action · " : "";
            Text(window, risk + (tool == "suggest_plan" ? "Allow Cercano to enter plan mode?" : "Allow Cercano to run a planning test?"));
            Assert.IsType<SelectableTextBlock>(Text(window, Disclosure + "\n" + args));
            Assert.False(Button(window, "Allow once").IsDefault);
            Button(window, "Deny");
            Assert.DoesNotContain(VisibleText(window), t => t.Text == "Enter plan mode?");
            AssertNoDisclosure(window);
            Assert.Empty(fixture.Decisions);
        });

    private const string ExperimentArgs = "{\"package\":\"./loader\",\"test\":\"TestRollout\"}";
    private const string ExperimentDisclosure = "Warning: tests execute arbitrary repository code and are not sandboxed; they may modify files, access credentials or the network, and start processes.\n"
        + "Command argv: [\"go\",\"test\",\"-count=1\",\"-timeout=60s\",\"-run=^TestRollout$\",\"./loader\"]\n"
        + "Directory: \"/work\"\nGOFLAGS is cleared; GOENV=off; other environment variables are inherited. Process timeout: 90s. Approval is for this invocation only (exact arguments), single-use, not reusable. Planning stays active.";

    [AvaloniaFact]
    public Task ExperimentKeepsCanonicalWarningWithoutDuplicateJson() =>
        WithPrompt("plan_experiment", ExperimentArgs, false, (_, _, window) =>
        {
            Text(window, "Allow Cercano to run a planning test?");
            Text(window, "Tool: plan_experiment");
            Assert.IsType<SelectableTextBlock>(Text(window, ExperimentDisclosure));
            Assert.DoesNotContain(VisibleText(window), t => t.Text?.Contains(ExperimentArgs) == true);
            AssertNoDisclosure(window);
            Button(window, "Allow once");
            Button(window, "Deny");
        }, ExperimentDisclosure);

    [AvaloniaFact]
    public Task ExperimentWithMismatchedCommandKeepsFullArgumentsVisible()
    {
        const string args = "{\"package\":\"./loader\",\"test\":\"TestDifferent\"}";
        return WithPrompt("plan_experiment", args, false, (_, _, window) =>
        {
            Assert.IsType<SelectableTextBlock>(Text(window, ExperimentDisclosure + "\n" + args));
            AssertNoDisclosure(window);
        }, ExperimentDisclosure);
    }

    [AvaloniaTheory]
    [InlineData("suggest_plan", Args)]
    [InlineData("plan_experiment", ExperimentArgs)]
    public Task AdditionalArgumentsAreSelectableBehindKeyboardDisclosure(string tool, string args)
    {
        const string extra = "\"future\" : {\"setting\":\"\\u0061\",\"setting\":null}";
        var disclosure = tool == "plan_experiment" ? ExperimentDisclosure : Disclosure;
        return WithPrompt(tool, args[..^1] + "," + extra + "}", false, (fixture, _, window) =>
        {
            Text(window, disclosure);
            if (tool == "suggest_plan") Text(window, Reason);
            var toggle = Assert.Single(ArgumentToggles(window));
            Assert.Equal("▸ Additional request arguments (1)", toggle.Content);
            Assert.True(toggle.Focus());
            Assert.DoesNotContain(VisibleText(window), t => t.Text?.Contains(extra) == true);
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            window.UpdateLayout();
            Assert.True(toggle.IsChecked);
            Assert.Equal("▾ Additional request arguments (1)", toggle.Content);
            Assert.IsType<SelectableTextBlock>(Text(window, "{\n  " + extra + "\n}"));
            Assert.Empty(fixture.Decisions);
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            window.UpdateLayout();
            Assert.False(toggle.IsChecked);
            Assert.DoesNotContain(VisibleText(window), t => t.Text?.Contains(extra) == true);
        }, disclosure);
    }

    private static IEnumerable<ToggleButton> ArgumentToggles(MainWindow window) =>
        window.GetVisualDescendants().OfType<ToggleButton>().Where(t => t.IsEffectivelyVisible &&
            AutomationProperties.GetName(t) == "Additional request arguments");

    private static void AssertNoDisclosure(MainWindow window)
    {
        Assert.Empty(ArgumentToggles(window));
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Expander>(), e => e.IsEffectivelyVisible);
    }

    private static IEnumerable<TextBlock> VisibleText(MainWindow window) =>
        window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible);

    private static TextBlock Text(MainWindow window, string text) => Assert.Single(VisibleText(window), t => t.Text == text);

    private static Button Button(MainWindow window, string label) => Assert.Single(
        window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, label));

    private static async Task WithPrompt(string tool, string args, bool destructive, Action<Fixture, string, MainWindow> check,
        string disclosure = Disclosure)
    {
        using var fixture = new Fixture(tool, args, destructive, disclosure);
        var model = new WorkspaceViewModel();
        await model.LoadAsync(fixture, "fixture", default);
        var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
        window.Show();
        try
        {
            model.Draft = "Synthetic request";
            var turn = model.Send();
            try
            {
                window.UpdateLayout();
                check(fixture, Assert.Single(model.Chats).Id, window);
            }
            finally
            {
                fixture.Finish.SetResult();
                await turn;
            }
        }
        finally { window.Close(); }
    }

    private sealed class Fixture(string tool, string args, bool destructive, string disclosure) : IAgentSession, ITurnSession, IPromptSession
    {
        public string ToolName => tool;
        public string RawArgs => args;
        public string? PinnedConversation => null;
        public ByteString Proof { get; } = ByteString.CopyFrom(new byte[32]);
        public TaskCompletionSource Finish { get; } = new();
        public List<(string Chat, string Tool, string Prompt, bool Allow, ByteString Proof)> Decisions { get; } = [];

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            if (tool is "request_plan_approval" or "request_autonomous_execution")
                yield return new() { ToolUseStart = new() { ToolUseId = "tool-1", ToolName = tool } };
            yield return new() { PermissionRequired = new()
            {
                ToolName = tool, ArgsJson = args, Disclosure = disclosure, Destructive = destructive,
                ToolUseId = "tool-1", InputRequestId = "prompt-1", SupportsExactDecision = true, DecisionProof = Proof
            }};
            await Finish.Task.WaitAsync(token);
            yield return new() { FinalResponse = new() };
        }

        public Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow, ByteString proof, CancellationToken token)
        {
            Decisions.Add((chat, tool, prompt, allow, proof));
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
