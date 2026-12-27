using System.Text;
using Avalonia.Media;
using Wire = global::Agent;
using Payload = global::Agent.StreamProcessResponse.PayloadOneofCase;

namespace Cercano.Desktop;

/// <summary>
/// Live state of one main-chat turn for the trailing working line (terminal parity:
/// cli/internal/ui chat_view.go IsBetweenPhases/renderTrailingActivity, turnstatus.go
/// turnStatusLine, model.go turnActivity/turnTokOut and the spinner/sweep animation).
/// Only data observed on the stream is shown: elapsed time since send, the
/// terminal's live output count (one non-empty token delta ≈ one token), the tool
/// tally, and the route once RouteSelected names it.
/// </summary>
internal sealed class TurnActivity
{
    internal const string Frames = "▌▘▀▝▐▗▄▖";
    internal static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(100);
    internal static readonly TimeSpan PulseCycle = TimeSpan.FromMilliseconds(1500);
    internal static readonly TimeSpan SweepCycle = TimeSpan.FromMilliseconds(1500);
    internal static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(50);
    internal static readonly TimeSpan StaleStream = TimeSpan.FromMilliseconds(500);
    internal const double SweepTail = 4.0, SweepPad = 4.0;

    private readonly Func<DateTimeOffset> clock;
    private bool dirty;

    public TurnActivity(Func<DateTimeOffset>? clock = null)
    {
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        Start = Now;
    }

    internal DateTimeOffset Now => clock();
    internal DateTimeOffset Start { get; }
    internal string Activity { get; private set; } = "thinking";
    internal int TokOut { get; private set; }
    internal int ToolsStarted { get; private set; }
    internal int ToolsDone { get; private set; }
    internal string Model { get; private set; } = "";
    internal bool Cloud { get; private set; }
    internal DateTimeOffset? LastTokenAt { get; private set; }
    internal int RunningTools { get; private set; }
    internal bool StreamingText { get; private set; }
    internal bool Active { get; private set; } = true;

    /// Raised on the UI thread when anything shown or the visibility inputs change.
    internal event Action? Changed;

    /// Folds one stream payload into the counters (model.go Update, chat* / toolEntry* cases).
    internal void Observe(Wire.StreamProcessResponse message)
    {
        switch (message.PayloadCase)
        {
            case Payload.RouteSelected:
                Set(Model, message.RouteSelected.Model, v => Model = v);
                Set(Cloud, message.RouteSelected.IsCloud, v => Cloud = v);
                break;
            case Payload.Progress:
                Set(Activity, "routing", v => Activity = v);
                break;
            case Payload.TokenDelta when message.TokenDelta.Content.Length != 0:
                Set(Activity, "writing", v => Activity = v);
                TokOut++;
                LastTokenAt = Now;
                dirty = true;
                break;
            case Payload.ToolUseStart:
                ToolsStarted++;
                Activity = ToolProgress(message.ToolUseStart.ToolName, ToolsStarted, ToolsDone);
                dirty = true;
                break;
            case Payload.ToolExecComplete:
                if (ToolsDone < ToolsStarted) ToolsDone++;
                if (ToolsStarted > 0) Activity = $"completed {ToolsDone}/{ToolsStarted} tools";
                dirty = true;
                break;
        }
    }

    /// Visibility inputs the transcript projection owns: running tool rows, a live
    /// assistant text row, and whether the turn is still open.
    internal void Sync(int runningTools, bool streamingText, bool active)
    {
        Set(RunningTools, runningTools, v => RunningTools = v);
        Set(StreamingText, streamingText, v => StreamingText = v);
        Set(Active, active, v => Active = v);
        Flush();
    }

    internal void End()
    {
        Set(Active, false, v => Active = v);
        Flush();
    }

    private void Flush()
    {
        if (!dirty) return;
        dirty = false;
        Changed?.Invoke();
    }

    private void Set<T>(T current, T value, Action<T> assign)
    {
        if (EqualityComparer<T>.Default.Equals(current, value)) return;
        assign(value);
        dirty = true;
    }

    /// chat_view.go IsBetweenPhases: shown while the turn is open, no tool is
    /// running, and either no reply text is streaming or it went quiet ≥ 500 ms.
    internal bool IsBetweenPhases(DateTimeOffset now)
    {
        if (!Active || RunningTools > 0) return false;
        if (StreamingText && LastTokenAt is { } last && now - last < StaleStream) return false;
        return true;
    }

    /// Time until a quiet live stream crosses the stale threshold; null when no
    /// such transition is pending (so no timer is needed for it).
    internal TimeSpan? QuietWake(DateTimeOffset now)
    {
        if (!Active || RunningTools > 0 || !StreamingText || LastTokenAt is not { } last) return null;
        var left = last + StaleStream - now;
        return left > TimeSpan.Zero ? left : null;
    }

    internal string StatusLine(DateTimeOffset now) => StatusLine(Activity, now - Start, TokOut, Model, Cloud);

    // turnstatus.go turnStatusLine/formatElapsed.
    internal static string StatusLine(string activity, TimeSpan elapsed, int tokOut, string model, bool cloud)
    {
        var parts = new List<string> { activity, FormatElapsed(elapsed) };
        if (tokOut > 0) parts.Add($"{tokOut} tok↑");
        if (model.Length != 0) parts.Add($"{model} ({(cloud ? "cloud" : "local")})");
        return string.Join(" · ", parts);
    }

    internal static string FormatElapsed(TimeSpan elapsed)
    {
        var secs = (long)Math.Max(0, elapsed.TotalSeconds);
        return secs < 60 ? $"{secs}s" : $"{secs / 60}m{secs % 60:00}s";
    }

    // turnstatus.go toolProgressActivity.
    internal static string ToolProgress(string tool, int started, int done)
    {
        tool = tool.Trim();
        if (tool.Length == 0) tool = "tool";
        if (started <= 0) return "running " + tool;
        return $"running {tool} (tool {started}, {Math.Max(0, done)} done)";
    }

    // model.go spinnerFrameAt / animateSpinnerGlyphAtForPalette / animateActivitySweepAt.
    internal static int FrameAt(DateTimeOffset t) =>
        (int)(t.ToUnixTimeMilliseconds() / (long)FrameInterval.TotalMilliseconds % Frames.Length);

    internal static string GlyphAt(DateTimeOffset t) => Frames[FrameAt(t)].ToString();

    internal static double PulseAt(DateTimeOffset t)
    {
        var cycle = (long)PulseCycle.TotalMilliseconds;
        var phase = (double)(t.ToUnixTimeMilliseconds() % cycle) / cycle;
        return 0.5 + 0.5 * Math.Sin(phase * 2 * Math.PI);
    }

    internal static double SweepPosAt(DateTimeOffset t, int columns)
    {
        var cycle = (long)SweepCycle.TotalMilliseconds;
        var progress = (double)(t.ToUnixTimeMilliseconds() % cycle) / cycle;
        return -SweepPad + progress * (columns + 2 * SweepPad);
    }

    // theme/color.go ActivityColorAt / SpinnerColorAt / Lerp (truncating channels).
    internal static Color ActivityColorAt(Color @base, Color peak, int column, double sweepPos)
    {
        var dist = Math.Abs(column - sweepPos);
        return dist >= SweepTail ? @base : Lerp(@base, peak, 1.0 - dist / SweepTail);
    }

    internal static Color SpinnerColorAt(Color @base, Color peak, double pulse) => Lerp(@base, peak, pulse);

    internal static Color Lerp(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    }

    /// One rendered frame: glyph, line, and a color per text element (rune) of the line.
    internal readonly record struct Frame(string Glyph, Color GlyphColor, string Line, IReadOnlyList<Color> LineColors);

    internal Frame Compose(DateTimeOffset now, Color activityBase, Color activityPeak, Color spinnerBase, Color spinnerPeak)
    {
        var line = StatusLine(now);
        var runes = line.EnumerateRunes().Count();
        var sweep = SweepPosAt(now, runes);
        var colors = new Color[runes];
        for (var col = 0; col < runes; col++) colors[col] = ActivityColorAt(activityBase, activityPeak, col, sweep);
        return new(GlyphAt(now), SpinnerColorAt(spinnerBase, spinnerPeak, PulseAt(now)), line, colors);
    }
}
