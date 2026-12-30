using System.ComponentModel;
using System.Globalization;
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
using static Cercano.Desktop.SettingsUi;

namespace Cercano.Desktop;

internal interface IGeneralConfigSession
{
    bool IsPinned { get; }
    Task<Wire.GetConfigResponse> ReadGeneralConfigAsync(CancellationToken token);
    Task<Wire.UpdateConfigResponse> UpdateGeneralConfigAsync(Wire.UpdateConfigRequest patch, CancellationToken token);
}

public sealed partial class AgentSession : IGeneralConfigSession
{
    async Task<Wire.GetConfigResponse> IGeneralConfigSession.ReadGeneralConfigAsync(CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        request.Token.ThrowIfCancellationRequested();
        using var call = client.GetConfigAsync(new(), deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: request.Token);
        return await call.ResponseAsync.ConfigureAwait(false);
    }

    async Task<Wire.UpdateConfigResponse> IGeneralConfigSession.UpdateGeneralConfigAsync(Wire.UpdateConfigRequest patch, CancellationToken token)
    {
        // The agent authorizes a pinned owner by its exact terminal binding. Like the terminal, refuse
        // changes that need an agent restart, because a pinned host must keep running.
        if (viewer || ControlLost.IsCompleted || IsPinned && (patch.OpenRuntime != "" || patch.OpenDefaultModel != "" ||
            patch.LlamaContextSize != "" || patch.LlamaGpuLayers != "")) throw new InvalidOperationException();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        request.Token.ThrowIfCancellationRequested();
        using var call = client.UpdateConfigAsync(patch, deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: request.Token);
        return await call.ResponseAsync.ConfigureAwait(false);
    }
}

public sealed partial class WorkspaceViewModel
{
    internal GeneralScope CaptureGeneralScope() => new(agent, lifetime, inventoryVersion, Viewing);
}

internal readonly record struct GeneralScope(IAgentSession? Session, CancellationToken Lifetime, long Generation, bool Viewing)
{
    internal bool Matches(GeneralScope other) => ReferenceEquals(Session, other.Session) && Lifetime == other.Lifetime &&
        Generation == other.Generation && Viewing == other.Viewing;
}

internal sealed record WatchdogSettings(bool Enabled, string Mode, bool Echo, decimal? Escalation)
{
    internal static bool IsMode(string? value) => value is "challenge-and-justify" or "strict";
    internal static bool IsEditableEscalation(decimal? value) => value is >= 1 and <= 99 && value == decimal.Truncate(value.Value);
}

// Null means unavailable, not an agent default.
internal sealed record GeneralValues(bool? Shutdown, WatchdogSettings? Watchdog, DevelopmentSettings? Development = null)
{
    internal static GeneralValues Read(Wire.GetConfigResponse config, bool shutdownWasSupported = false)
    {
        WatchdogSettings? watchdog = WatchdogSettings.IsMode(config.WatchdogMode) &&
            int.TryParse(config.WatchdogEscalateAfter, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count > 0
                ? new(config.WatchdogEnabled, config.WatchdogMode, config.WatchdogEcho, count) : null;

        // Proto3 omits false. A true value proves support; a positive absolute memory field
        // also proves it on this agent lineage (field 31 was introduced after shutdown, field 30),
        // as does the explicit support flag in field 34.
        // During read-back, reuse the pre-write evidence only if the reply still looks like
        // a populated config. An empty response must never verify that a write set false.
        var supportsShutdown = config.AgentShutdownOnLastClient || config.SupportsLlamaSettings ||
            (shutdownWasSupported && (watchdog != null || config.Port.Length != 0)) ||
            int.TryParse(config.MistralrsPaMemoryMb, NumberStyles.None, CultureInfo.InvariantCulture, out var memory) && memory > 0;
        return new(supportsShutdown ? config.AgentShutdownOnLastClient : null, watchdog, DevelopmentSettings.Read(config));
    }

    private const string InvalidWatchdog = "Choose a supported mode and a whole escalation number from 1 to 99.";

    internal Wire.UpdateConfigRequest Patch(GeneralValues draft)
    {
        var patch = new Wire.UpdateConfigRequest();
        if (Shutdown is { } oldShutdown && draft.Shutdown is { } shutdown && shutdown != oldShutdown)
            patch.AgentShutdownOnLastClient = Flag(shutdown);
        if (Watchdog is { } old && draft.Watchdog is { } value)
        {
            if (old.Enabled != value.Enabled) patch.WatchdogEnabled = Flag(value.Enabled);
            if (old.Echo != value.Echo) patch.WatchdogEcho = Flag(value.Echo);
            if (old.Mode != value.Mode)
            {
                if (!WatchdogSettings.IsMode(value.Mode)) throw new ArgumentException(InvalidWatchdog);
                patch.WatchdogMode = value.Mode;
            }
            if (old.Escalation != value.Escalation)
            {
                if (!WatchdogSettings.IsEditableEscalation(value.Escalation)) throw new ArgumentException(InvalidWatchdog);
                patch.WatchdogEscalateAfter = value.Escalation!.Value.ToString("0", CultureInfo.InvariantCulture);
            }
        }
        if (Development is { } before && draft.Development is { } after) before.AddChanges(after, patch);
        return patch;
    }

    internal bool Confirms(Wire.UpdateConfigRequest patch) => DevelopmentSettings.Confirms(Development, patch) &&
        (patch.AgentShutdownOnLastClient == "" || Shutdown is { } shutdown && patch.AgentShutdownOnLastClient == Flag(shutdown)) &&
        ((patch.WatchdogEnabled == "" && patch.WatchdogEcho == "" && patch.WatchdogMode == "" && patch.WatchdogEscalateAfter == "") ||
         Watchdog is { } wd &&
         (patch.WatchdogEnabled == "" || patch.WatchdogEnabled == Flag(wd.Enabled)) &&
         (patch.WatchdogEcho == "" || patch.WatchdogEcho == Flag(wd.Echo)) &&
         (patch.WatchdogMode == "" || patch.WatchdogMode == wd.Mode) &&
         (patch.WatchdogEscalateAfter == "" || patch.WatchdogEscalateAfter == wd.Escalation?.ToString("0", CultureInfo.InvariantCulture)));

    private static string Flag(bool value) => value ? "true" : "false";
}

internal sealed record GeneralState(string Message, GeneralValues? Values = null, bool CanWrite = false, bool Busy = false,
    ConfigAccess? Access = null)
{
    internal bool CanEdit(string field) => CanWrite && Access?.Allows(field) == true;
}

// UI-context controller. No RPC success or error is published after the page or workspace scope changes.
internal sealed class GeneralConfig(WorkspaceViewModel workspace, Action<GeneralState> publish)
{
    private CancellationTokenSource? pending;
    private CancellationToken pageToken = new(true);
    private GeneralScope scope;
    internal GeneralState State { get; private set; } = new("Refresh to load General settings.");
    internal bool CanRefresh => !pageToken.IsCancellationRequested && Unavailable(workspace.CaptureGeneralScope()) == null;

    internal void Reset() => Reset(new(true));

    private void Reset(CancellationToken token)
    {
        var old = pending;
        pending = null;
        pageToken = token;
        scope = workspace.CaptureGeneralScope();
        old?.Cancel();
        Show(new(Unavailable(scope) ?? "Refresh to load General settings."));
    }

    internal void ScopeChanged()
    {
        if (!scope.Matches(workspace.CaptureGeneralScope())) Reset(pageToken);
    }

    internal Task RefreshAsync(CancellationToken token)
    {
        Reset(token);
        if (Unavailable(scope) != null || token.IsCancellationRequested) return Task.CompletedTask;
        return RunAsync((IGeneralConfigSession)scope.Session!, null);
    }

    internal Task ApplyAsync(GeneralValues draft)
    {
        if (!CanRefresh || !scope.Matches(workspace.CaptureGeneralScope()) ||
            State is not { CanWrite: true, Busy: false, Values: { } values } ||
            scope.Session is not IGeneralConfigSession session) return Task.CompletedTask;
        Wire.UpdateConfigRequest patch;
        try { patch = values.Patch(draft); }
        catch (ArgumentException error)
        {
            Show(State with { Message = error.Message });
            return Task.CompletedTask;
        }
        return patch.CalculateSize() == 0 || State.Access?.Allows(patch) != true ? Task.CompletedTask : RunAsync(session, patch);
    }

    private async Task RunAsync(IGeneralConfigSession session, Wire.UpdateConfigRequest? patch)
    {
        var captured = scope;
        var knownShutdown = patch != null && State.Values?.Shutdown != null;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(pageToken, captured.Lifetime);
        pending = request;
        void Changed(object? sender, PropertyChangedEventArgs args) => ScopeChanged();
        workspace.PropertyChanged += Changed;
        bool IsCurrent() => pending == request && captured.Matches(workspace.CaptureGeneralScope());
        bool CanPublish() => IsCurrent() && !request.IsCancellationRequested;
        try
        {
            Show(new(patch == null ? "Loading General settings…" : "Saving and verifying General settings…", Busy: true));
            request.Token.ThrowIfCancellationRequested();
            if (patch != null)
            {
                var result = await session.UpdateGeneralConfigAsync(patch, request.Token).WaitAsync(request.Token);
                if (!CanPublish()) return;
                if (!result.Success)
                {
                    Show(new("The agent did not accept the change. Refresh before editing again."));
                    return;
                }
            }
            var config = await session.ReadGeneralConfigAsync(request.Token).WaitAsync(request.Token);
            if (!CanPublish()) return;
            var values = GeneralValues.Read(config, knownShutdown);
            if (patch != null && !values.Confirms(patch))
            {
                Show(new("The agent’s read-back did not match the change. Refresh before editing again.", values));
                return;
            }
            Show(new(patch == null ? "" :
                patch.AgentShutdownOnLastClient == "" ? "Changes verified." : "Changes verified. Shutdown behavior takes effect after an agent restart.",
                values, CanWrite: true, Access: ConfigAccess.Read(config, session.IsPinned)));
        }
        catch (Exception error) when (error is RpcException or OperationCanceledException or IOException or InvalidOperationException)
        {
            if (CanPublish()) Show(new(error switch
            {
                RpcException { StatusCode: StatusCode.Unimplemented } => "This agent does not support the requested General settings operation.",
                RpcException { StatusCode: StatusCode.PermissionDenied or StatusCode.Unauthenticated } => "The agent denied the General settings operation. Refresh before editing again.",
                _ when patch != null => "Could not verify the change. It may have been applied. Refresh before editing again.",
                _ => "Could not load General settings. Refresh to try again."
            }));
        }
        finally
        {
            workspace.PropertyChanged -= Changed;
            if (pending == request)
            {
                pending = null;
                if (request.IsCancellationRequested && IsSameScope())
                    Show(new(Unavailable(captured) ?? "Refresh to load General settings."));
            }
        }
        bool IsSameScope() => captured.Matches(workspace.CaptureGeneralScope());
    }

    private static string? Unavailable(GeneralScope value) => value switch
    {
        { Viewing: true } => "General settings are unavailable in read-only viewer mode.",
        { Session: null } => "Connect to an agent to load General settings.",
        _ when value.Lifetime.IsCancellationRequested => "Connect to an agent to load General settings.",
        { Session: not IGeneralConfigSession } => "General settings are unavailable on this connection.",
        _ => null
    };

    private void Show(GeneralState state) { State = state; publish(state); }
}

/// <summary>Agent-backed General settings; the shell owns navigation and scrolling.</summary>
public sealed partial class GeneralSettings : UserControl, ISettingsPage
{
    private static readonly string[] Modes = ["challenge-and-justify", "strict"];
    private readonly GeneralConfig config;
    private readonly ToggleSwitch shutdown = Switch(), enabled = Switch(), echo = Switch();
    private readonly ComboBox mode = Choice(new() { ItemsSource = new[] { "Challenge and justify", "Strict" } });
    private readonly NumericUpDown escalation = new() { Minimum = 1, Maximum = 99, Width = 100, FormatString = "0", Increment = 1 };
    private readonly Button apply = ActionButton(new() { Content = "Apply changes" }, "Gold", "Create"),
        refresh = ActionButton(new() { Content = "Refresh" }, "Cyan");
    private readonly TextBlock status = Text(""), agentSupport = Text(""), watchdogSupport = Text(""),
        accessNote = Text("");
    private CancellationToken shellToken = new(true);
    private bool rendering;

    public GeneralSettings(WorkspaceViewModel workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        config = new(workspace, Render);
        escalation.Bind(NumericUpDown.BackgroundProperty, new DynamicResourceExtension("Deep"));
        var setup = ActionButton(new() { Content = "Processing setup…" }, "Cyan");
        setup.Click += (_, _) => workspace.OpenSetup?.Invoke();
        Content = Page("General", "Manage tool permissions, agent lifetime and execution checks.",
            Row("Processing setup", "Discover resources, then review and apply a plan.", setup),
            ApprovalGroup(workspace),
            AlertGroup(workspace.Alerts),
            accessNote,
            Group("Agent", Row("Stop agent on exit", "Shut down an auto-launched agent when its last client disconnects. Changes require an agent restart.", shutdown), agentSupport),
            Group("Watchdog", Row("Check agent activity", "Monitor work for repeated or unproductive actions.", enabled),
                Row("Intervention mode", "Choose how the agent must respond to a check.", mode),
                Row("Show checks in chat", "Include watchdog feedback in the transcript.", echo),
                Row("Escalate after", "Number of repeated checks before escalation.", escalation), watchdogSupport),
            DevelopmentGroups(),
            Stack(10, Flow(apply, refresh), status));
        apply.Click += async (_, _) => await config.ApplyAsync(Draft());
        refresh.Click += async (_, _) => await RefreshAsync(shellToken);
        shutdown.IsCheckedChanged += (_, _) => UpdateApply();
        enabled.IsCheckedChanged += (_, _) => UpdateApply();
        echo.IsCheckedChanged += (_, _) => UpdateApply();
        mode.SelectionChanged += (_, _) => UpdateApply();
        escalation.ValueChanged += (_, _) => UpdateApply();
        void WorkspaceChanged(object? sender, PropertyChangedEventArgs args) { config.ScopeChanged(); CheckApprovalScope(workspace); }
        Visual[] visibilityPath = [];
        void VisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property == IsVisibleProperty && visibilityPath.Any(visual => !visual.IsVisible)) Stop();
        }
        AttachedToVisualTree += (_, _) =>
        {
            workspace.PropertyChanged += WorkspaceChanged;
            visibilityPath = [this, .. this.GetVisualAncestors()];
            foreach (var visual in visibilityPath) visual.PropertyChanged += VisibilityChanged;
            config.ScopeChanged();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            workspace.PropertyChanged -= WorkspaceChanged;
            foreach (var visual in visibilityPath) visual.PropertyChanged -= VisibilityChanged;
            visibilityPath = [];
            Stop();
        };
        foreach (var field in DevelopmentSwitches) field.IsCheckedChanged += (_, _) => UpdateApply();
        foreach (var field in DevelopmentNumbers) field.ValueChanged += (_, _) => UpdateApply();
        config.Reset();
    }

    private void Stop() { shellToken = new(true); config.Reset(); ClearApproval(); }

    public async Task RefreshAsync(CancellationToken token)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(() => RefreshAsync(token));
            return;
        }
        shellToken = token;
        await Task.WhenAll(config.RefreshAsync(token), LoadApprovalAsync());
    }

    private GeneralValues Draft() => new(shutdown.IsChecked,
        new(enabled.IsChecked == true, mode.SelectedIndex is 0 or 1 ? Modes[mode.SelectedIndex] : "", echo.IsChecked == true, escalation.Value),
        DraftDevelopment());

    private void UpdateApply()
    {
        if (rendering) return;
        try
        {
            apply.IsEnabled = config.CanRefresh && config.State is { CanWrite: true, Busy: false, Values: { } values } &&
                values.Patch(Draft()).CalculateSize() != 0;
        }
        catch (ArgumentException) { apply.IsEnabled = false; }
    }

    private void Render(GeneralState state)
    {
        rendering = true;
        var watchdog = state.Values?.Watchdog;
        shutdown.IsChecked = state.Values?.Shutdown;
        enabled.IsChecked = watchdog?.Enabled;
        echo.IsChecked = watchdog?.Echo;
        mode.SelectedIndex = Array.IndexOf(Modes, watchdog?.Mode);
        escalation.Maximum = Math.Max(99, watchdog?.Escalation ?? 99);
        escalation.Value = watchdog?.Escalation;
        shutdown.IsEnabled = state.CanEdit("agent_shutdown_on_last_client") && state.Values?.Shutdown != null;
        enabled.IsEnabled = state.CanEdit("watchdog_enabled") && watchdog != null;
        mode.IsEnabled = state.CanEdit("watchdog_mode") && watchdog != null;
        echo.IsEnabled = state.CanEdit("watchdog_echo") && watchdog != null;
        escalation.IsEnabled = state.CanEdit("watchdog_escalate_after") && watchdog != null;
        accessNote.Text = state.Access is { ReadOnly: true } ? "This agent does not accept changes to these settings."
            : "This agent accepts changes to only some settings. The other settings are read-only.";
        accessNote.IsVisible = state.Access is { Limited: true };
        RenderDevelopment(state);
        status.Text = state.Message;
        agentSupport.Text = "Shutdown support could not be verified on this agent.";
        agentSupport.IsVisible = state.Values is { Shutdown: null };
        watchdogSupport.Text = "Watchdog settings are unavailable on this agent.";
        watchdogSupport.IsVisible = state.Values is { Watchdog: null };
        refresh.IsEnabled = !state.Busy && config.CanRefresh;
        rendering = false;
        UpdateApply();
    }

    private static ToggleSwitch Switch() => new() { OnContent = "", OffContent = "" };
}
