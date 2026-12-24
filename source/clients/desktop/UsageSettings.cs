using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Grpc.Core;
using Wire = global::Agent;

[assembly: InternalsVisibleTo("Cercano.Desktop.Tests")]

namespace Cercano.Desktop;

public interface IUsageSession
{
    Task<Wire.GetTokenMetricsResponse> ReadTokenMetricsAsync(string preset, CancellationToken token);
    Task<Wire.GetContextUsageResponse> ReadContextUsageAsync(string conversationId, CancellationToken token);
}

public sealed partial class AgentSession : IUsageSession
{
    public async Task<Wire.GetTokenMetricsResponse> ReadTokenMetricsAsync(string preset, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        request.Token.ThrowIfCancellationRequested();
        using var call = client.GetTokenMetricsAsync(new() { Preset = preset, Timezone = "UTC", Population = "attempts" },
            deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: request.Token);
        return await call.ResponseAsync.ConfigureAwait(false);
    }

    public async Task<Wire.GetContextUsageResponse> ReadContextUsageAsync(string conversationId, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        request.Token.ThrowIfCancellationRequested();
        using var call = client.GetContextUsageAsync(new() { ConversationId = conversationId },
            deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: request.Token);
        return await call.ResponseAsync.ConfigureAwait(false);
    }
}

public sealed partial class WorkspaceViewModel
{
    internal UsageScope CaptureUsageScope(bool context) => new(agent, lifetime, context ? selected : null, Viewing);
}

internal sealed record UsageScope(IAgentSession? Session, CancellationToken Lifetime, ChatSummary? Chat, bool Viewing)
{
    internal bool Matches(UsageScope other) => ReferenceEquals(Session, other.Session) && Lifetime == other.Lifetime &&
        ReferenceEquals(Chat, other.Chat) && Viewing == other.Viewing;
}

internal sealed record UsageReading(string? Message = null, Wire.GetTokenMetricsResponse? Metrics = null,
    Wire.GetContextUsageResponse? Context = null, string? ChatTitle = null);

// All state transitions run on the caller's UI context. A request listens for scope changes even
// before attachment, so selecting A → B → A cannot bring an old reading back to A.
internal sealed class UsageRefresh(WorkspaceViewModel workspace, bool context, Action<UsageReading> publish)
{
    private CancellationTokenSource? pending;
    private UsageScope? displayedScope;

    internal void ScopeChanged()
    {
        if (displayedScope is { } scope && !scope.Matches(workspace.CaptureUsageScope(context))) Reset();
    }

    internal void Reset()
    {
        var previous = pending;
        pending = null;
        displayedScope = null;
        previous?.Cancel();
        publish(new(Availability(workspace.CaptureUsageScope(context)) ?? "Refresh to load usage."));
    }

    private string? Availability(UsageScope scope) => scope switch
    {
        { Viewing: true } => "Usage reports are unavailable in read-only viewer mode.",
        { Session: null } => "Connect to an agent to view usage.",
        { Session: not IUsageSession } => "Usage reports are unavailable on this connection.",
        _ when scope.Lifetime.IsCancellationRequested => "Connect to an agent to view usage.",
        _ when context && string.IsNullOrWhiteSpace(scope.Chat?.Id) => "Select a conversation to view context usage.",
        _ => null
    };

    internal async Task RefreshAsync(string preset, CancellationToken token)
    {
        var previous = pending;
        pending = null;
        previous?.Cancel();
        var scope = displayedScope = workspace.CaptureUsageScope(context);
        if (Availability(scope) is { } unavailable) { publish(new(unavailable)); return; }
        if (token.IsCancellationRequested) { publish(new("Refresh to load usage.")); return; }

        var session = (IUsageSession)scope.Session!;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, scope.Lifetime);
        pending = request;
        void OnWorkspaceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => ScopeChanged();
        workspace.PropertyChanged += OnWorkspaceChanged;
        bool IsCurrent() => pending == request && scope.Matches(workspace.CaptureUsageScope(context));
        try
        {
            publish(new(context ? "Loading context usage…" : "Loading token metrics…"));
            request.Token.ThrowIfCancellationRequested();
            var reading = context
                ? new UsageReading(Context: await session.ReadContextUsageAsync(scope.Chat!.Id, request.Token)
                    .WaitAsync(request.Token), ChatTitle: scope.Chat.Title)
                : new UsageReading(Metrics: await session.ReadTokenMetricsAsync(preset, request.Token).WaitAsync(request.Token));
            if (IsCurrent())
                publish(request.IsCancellationRequested ? new(Availability(scope) ?? "Refresh to load usage.") : reading);
        }
        catch (Exception error) when (error is RpcException or OperationCanceledException or IOException or InvalidOperationException)
        {
            // Never surface RPC detail, trailers, exception messages or accounting last_error.
            if (IsCurrent()) publish(new(request.IsCancellationRequested ? Availability(scope) ?? "Refresh to load usage." : error switch
            {
                RpcException { StatusCode: StatusCode.Unimplemented } => "This agent does not support this usage report.",
                RpcException { StatusCode: StatusCode.PermissionDenied or StatusCode.Unauthenticated } => "The agent denied access to this usage report.",
                RpcException { StatusCode: StatusCode.DeadlineExceeded } => "The usage request timed out. Refresh to try again.",
                _ => "Could not load usage. Refresh to try again."
            }));
        }
        finally
        {
            workspace.PropertyChanged -= OnWorkspaceChanged;
            if (pending == request) pending = null;
        }
    }
}

/// <summary>Read-only agent usage pages. The settings shell owns scrolling and starts refreshes.</summary>
public sealed class UsageSettings : UserControl, ISettingsPage
{
    private static readonly string[] Presets = ["today", "7d", "30d", "all"];
    private readonly WorkspaceViewModel workspace;
    private readonly UsageRefresh refresh;
    private readonly ContextEditor? edit;
    private readonly ContextMaintenance? maintenance;
    private readonly Border report = new();
    private readonly ComboBox? period;
    private CancellationToken? shellToken;
    private Visual[] visibilityPath = [];

    public UsageSettings(WorkspaceViewModel workspace, bool context)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        this.workspace = workspace;
        refresh = new(workspace, context, ShowReading);
        var heading = Text(context ? "Context" : "Token metrics", 29, "Strong");
        heading.FontWeight = FontWeight.SemiBold;
        var page = Stack(26, Stack(6, heading, Text(context
            ? "Read-only breakdown of the selected conversation’s context window."
            : "Reported token consumption across conversations.", 15)));
        if (!context)
        {
            period = new ComboBox
            {
                ItemsSource = new[] { "Today", "Past 7 days", "Past 30 days", "All time" },
                SelectedIndex = 1, Width = 220, CornerRadius = new(4), FontSize = 14,
                Padding = new(12, 7), VerticalAlignment = VerticalAlignment.Center
            };
            period.Bind(ComboBox.BackgroundProperty, new DynamicResourceExtension("Deep"));
            period.Bind(ComboBox.ForegroundProperty, new DynamicResourceExtension("Body"));
            period.Bind(ComboBox.BorderBrushProperty, new DynamicResourceExtension("Line"));
            AutomationProperties.SetName(period, "Reporting period");
            period.SelectionChanged += async (_, _) =>
            {
                if (shellToken is { } token && !token.IsCancellationRequested && period.SelectedIndex >= 0)
                    await RefreshAsync(token);
            };
            page.Children.Add(GridRow("*,Auto", Stack(4, Text("Reporting period", 16, "Strong"), Text("Calendar days in UTC")), period));
        }
        if (context) page.Children.Add(edit = new ContextEditor(workspace));
        page.Children.Add(report);
        if (context) page.Children.Add(maintenance = new ContextMaintenance(workspace));
        if (maintenance is not null)
        {
            // Context actions change usage on the agent; re-read the usage report after
            // a successful action without resetting the maintenance control itself.
            maintenance.ActionCompleted += () =>
            {
                if (shellToken is { } token && !token.IsCancellationRequested)
                    _ = refresh.RefreshAsync(Presets[Math.Clamp(period?.SelectedIndex ?? 1, 0, Presets.Length - 1)], token);
            };
        }
        Content = page;
        refresh.Reset();
        AttachedToVisualTree += (_, _) =>
        {
            workspace.PropertyChanged += WorkspaceChanged;
            visibilityPath = [this, .. this.GetVisualAncestors()];
            foreach (var visual in visibilityPath) visual.PropertyChanged += VisibilityChanged;
            refresh.ScopeChanged();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            workspace.PropertyChanged -= WorkspaceChanged;
            foreach (var visual in visibilityPath) visual.PropertyChanged -= VisibilityChanged;
            visibilityPath = [];
            StopReading();
        };
    }

    private void VisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        // The shell hides cached pages rather than detaching them. Its original refresh may
        // already have completed, so a later period change also needs visibility cancellation.
        if (args.Property == IsVisibleProperty && visibilityPath.Any(visual => !visual.IsVisible)) StopReading();
    }

    private void StopReading()
    {
        edit?.Reset(new CancellationToken(true));
        maintenance?.Reset(new CancellationToken(true));
        shellToken = null;
        refresh.Reset();
    }

    private void WorkspaceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => refresh.ScopeChanged();

    public async Task RefreshAsync(CancellationToken token)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(() => RefreshAsync(token));
            return;
        }
        edit?.Reset(token);
        maintenance?.Reset(token);
        shellToken = token;
        var index = period?.SelectedIndex ?? 1;
        await refresh.RefreshAsync(Presets[Math.Clamp(index, 0, Presets.Length - 1)], token);
    }

    private void ShowReading(UsageReading reading) => report.Child = reading switch
    {
        { Metrics: { } metrics } => MetricsReport(metrics),
        { Context: { } context } => ContextReport(context, reading.ChatTitle),
        _ => Panel(Text(reading.Message ?? "No usage reading available."))
    };

    private static Control MetricsReport(Wire.GetTokenMetricsResponse report)
    {
        if (report.Totals is not { Records: >= 0 } totals) return Panel(Text("No token metrics reading available."));
        var view = Stack(26);
        if (totals.Records == 0) view.Children.Add(Panel(Text("No token usage records for this period.")));
        else
        {
            view.Children.Add(GridRow("*,12,*,12,*", Stat("Input", Count(totals.Input, totals.Records), "Cyan"), new Border(),
                Stat("Output", Count(totals.Output, totals.Records), "Gold"), new Border(),
                Stat("Total tokens", TotalLabel(totals), "Lime")));

            var total = Total(totals);
            foreach (var (dimension, title, color) in new[] { ("model", "By model", "Lime"), ("source", "By source", "Cyan"), ("provider", "By provider", "Gold") })
            {
                var rows = report.Breakdowns.Where(item => item.Dimension == dimension).Take(50).Select(item =>
                    Meter(DisplayLabel(item.Value), TotalLabel(item.Totals), Share(Total(item.Totals), total), color)).ToArray();
                if (rows.Length != 0) view.Children.Add(Group(title, rows));
            }
            if (report.Buckets.Count != 0)
            {
                var buckets = report.Buckets.Take(120).ToArray();
                var largest = buckets.Max(bucket => Total(bucket.Totals));
                view.Children.Add(Group("Over time (UTC)", buckets.Select(bucket => Meter(
                    BucketLabel(bucket), TotalLabel(bucket.Totals), Share(Total(bucket.Totals), largest), "Cyan")).ToArray()));
            }
        }
        var notes = Stack(6, Text("Reported inference attempts only · not billing-grade accounting."));
        if (totals.Incomplete > 0 || totals.Unfinished > 0)
            notes.Children.Add(Text($"Incomplete records: {totals.Incomplete:N0} · unfinished attempts: {totals.Unfinished:N0}", 14, "Warning"));
        if (report.Health is { } health && (health.CoverageIncomplete || health.Pending > 0 || health.Lost > 0 || health.Uncertain > 0 || health.WriteFailures > 0))
            notes.Children.Add(Text("Global accounting coverage may be incomplete. Empty periods do not imply zero usage.", 14, "Warning"));
        if (report.BreakdownsTruncated) notes.Children.Add(Text("Some breakdown entries are omitted; totals cover the full report."));
        view.Children.Add(notes);
        return view;
    }

    private static Control ContextReport(Wire.GetContextUsageResponse usage, string? title)
    {
        var known = usage.UsageSource is "live" or "snapshot";
        var hasEstimate = known && usage.EstimatedRequestTokens > 0;
        int? used = known ? hasEstimate ? usage.EstimatedRequestTokens : Nonnegative(usage.TokensUsed) : null;
        int? window = usage.ContextWindowKnown && usage.ModelMax > 0 ? usage.ModelMax : null;
        var view = Stack(26, Group(DisplayLabel(title ?? "Conversation"), Meter("Window used",
            $"{Number(used)} / {Number(window)}", Share(used, window), "Lime"),
            Text(usage.UsageSource switch
            {
                "live" => "Live request accounting (estimated).",
                "snapshot" => "Saved request accounting (estimated).",
                _ => "Request usage has not been computed yet."
            }), Text($"Raw conversation history: {(usage.RawTokens > 0 ? Number(usage.RawTokens) : "Unavailable")}")));
        if (usage.UsageStale && known)
            view.Children.Add(Text("This reading predates newer turns and is a lower bound.", 14, "Warning"));
        view.Children.Add(Group("Context composition", hasEstimate ?
            [Part("Conversation messages", usage.MessageTokens, "Gold"), Part("Instructions", usage.SystemTokens, "Lime"),
             Part("Tool definitions", usage.ToolSchemaTokens, "Cyan"), Part("Output reserve", usage.OutputReserveTokens, "Muted")] :
            [Text("Request composition is unavailable.")]));
        view.Children.Add(Group("Compaction", Text(usage.Compacting ? "Compaction in progress…" : "No compaction in progress.")));
        return view;

        Control Part(string name, int tokens, string color) => Meter(name, Number(Nonnegative(tokens)), Share(Nonnegative(tokens), used), color);
    }

    private static int? Nonnegative(int value) => value >= 0 ? value : null;
    private static string Number(int? value) => value?.ToString("N0") ?? "Unknown";
    private static double? Share(decimal? amount, decimal? total) => amount >= 0 && total > 0
        ? (double)(amount.Value / total.Value) : null;
    private static bool Reported(Wire.TokenMetricCount? count) => count is { KnownRecords: > 0, Tokens: >= 0 };
    private static string Count(Wire.TokenMetricCount? count, long records) => !Reported(count) ? "Unknown"
        : $"{count!.Tokens:N0}" + (count.KnownRecords < records ? " (partial)" : "");
    private static decimal? Total(Wire.TokenMetricTotals? totals) => totals is { Records: > 0 } && Reported(totals.Input) && Reported(totals.Output)
        ? (decimal)totals.Input.Tokens + totals.Output.Tokens : null;
    private static string TotalLabel(Wire.TokenMetricTotals? totals) => totals?.Records == 0 ? "No records"
        : Total(totals) is { } amount ? $"{amount:N0}" +
            (totals!.Input.KnownRecords < totals.Records || totals.Output.KnownRecords < totals.Records ? " (partial)" : "") : "Unknown";

    private static string BucketLabel(Wire.TokenMetricBucket bucket)
    {
        static string Date(long micros) => DateTimeOffset.FromUnixTimeMilliseconds(micros / 1000).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        try
        {
            var start = Date(bucket.StartUnixMicros);
            var end = Date(bucket.EndUnixMicros - 1);
            return (start == end ? start : $"{start} – {end}") + (bucket.Partial ? " (partial)" : "");
        }
        catch (ArgumentOutOfRangeException) { return "Unknown interval"; }
    }

    private static string DisplayLabel(string value) => string.IsNullOrWhiteSpace(value) ? "Unknown"
        : new string(value.Take(160).Select(c => char.IsControl(c) ? ' ' : c).ToArray());

    private static TextBlock Text(string value, double size = 14, string ink = "Muted")
    {
        var text = new TextBlock { Text = value, FontSize = size, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(ink));
        return text;
    }

    private static StackPanel Stack(double spacing, params Control[] children)
    {
        var stack = new StackPanel { Spacing = spacing };
        stack.Children.AddRange(children);
        return stack;
    }

    private static Grid GridRow(string columns, params Control[] children)
    {
        var row = new Grid { ColumnDefinitions = new(columns) };
        for (var i = 0; i < children.Length; i++) { Grid.SetColumn(children[i], i); row.Children.Add(children[i]); }
        return row;
    }

    private static Border Panel(Control child, double padding = 18)
    {
        var panel = new Border { Child = child, CornerRadius = new(7), Padding = new(padding) };
        panel.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Surface"));
        return panel;
    }

    private static Control Stat(string label, string amount, string color) => Panel(Stack(8, Text(label), Text(amount, 24, color)));

    private static Control Group(string label, params Control[] rows)
    {
        var body = Stack(0);
        foreach (var row in rows)
        {
            if (body.Children.Count != 0)
            {
                var line = new Border { Height = 1 };
                line.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Line"));
                body.Children.Add(line);
            }
            body.Children.Add(new Border { Child = row, Padding = new(18, 12) });
        }
        return Stack(10, Text(label, 14, "Gold"), Panel(body, 0));
    }

    private static Control Meter(string label, string amount, double? fraction, string color)
    {
        var bar = new Grid { Height = 7, VerticalAlignment = VerticalAlignment.Center };
        if (fraction is { } value)
        {
            var fill = Math.Clamp(value, 0, 1);
            bar.Bind(Grid.BackgroundProperty, new DynamicResourceExtension("Line"));
            bar.ColumnDefinitions.Add(new(fill, GridUnitType.Star));
            bar.ColumnDefinitions.Add(new(1 - fill, GridUnitType.Star));
            var segment = new Border { CornerRadius = new(2) };
            segment.Bind(Border.BackgroundProperty, new DynamicResourceExtension(color));
            bar.Children.Add(segment);
        }
        var count = Text(amount, 14, color);
        count.TextAlignment = TextAlignment.Right;
        count.FontFamily = new("Menlo, Consolas, monospace");
        return GridRow("170,*,20,116", Text(label, 15, "Body"), bar, new Border(), count);
    }
}
