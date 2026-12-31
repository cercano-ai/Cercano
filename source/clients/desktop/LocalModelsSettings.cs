using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.VisualTree;
using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

public interface ILocalModelsSession
{
    Task<Wire.ListRuntimeModelsResponse> ListRuntimeModelsAsync(CancellationToken token);
}

public sealed partial class AgentSession : ILocalModelsSession
{
    async Task<Wire.ListRuntimeModelsResponse> ILocalModelsSession.ListRuntimeModelsAsync(CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        request.Token.ThrowIfCancellationRequested();
        using var call = client.ListRuntimeModelsAsync(new Wire.ListRuntimeModelsRequest(),
            deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: request.Token);
        return await call.ResponseAsync.ConfigureAwait(false);
    }
}

public sealed partial class LocalModelsSettings : UserControl, ISettingsPage
{
    private sealed record Row(string Name, string Runtime, string Details, string State, bool Active, bool Recommended);
    private readonly WorkspaceViewModel workspace;
    private readonly TextBox search = SettingsUi.Field(new() { PlaceholderText = "Search models", MaxLength = 100 }, double.NaN);
    private readonly ComboBox runtime = SettingsUi.Choice(new() { ItemsSource = new[] { "All runtimes", "Ollama", "llama.cpp", "Mistral.rs", "Other" }, SelectedIndex = 0 }, 170);
    private readonly Button refresh = SettingsUi.ActionButton(new() { Content = "Refresh", IsEnabled = false });
    private readonly TextBlock summary = Label("");
    private readonly TextBlock status = Label("");
    // The settings shell measures pages inside a ScrollViewer. Bound the inner viewport
    // so ListBox's virtualizing panel never measures the entire catalog.
    private readonly ListBox inventory = new()
    {
        MaxHeight = 440, ItemTemplate = new FuncDataTemplate<Row>((row, _) => row is null ? null : ModelCard(row))
    };
    private readonly StackPanel tierSection = new() { Spacing = 8 };
    private readonly StackPanel tierEditor = new() { Spacing = 8 };
    private readonly TextBlock tierStatus = Label("Refresh to read model tiers.");
    private readonly TextBlock activeRuntime = Label("");
    private readonly TextBlock effectiveModel = Label("");
    private readonly ComboBox tier = new()
    {
        Width = 320,
        PlaceholderText = "Open tier", ItemsSource = LocalModelTiers.Slots,
        ItemTemplate = new FuncDataTemplate<LocalModelTiers.Slot>((slot, _) => Label(slot?.Label ?? ""))
    };
    private readonly ComboBox model = new()
    {
        PlaceholderText = "Choose a downloaded model", MaxDropDownHeight = 320, Width = 320,
        ItemTemplate = new FuncDataTemplate<LocalModelTiers.Candidate>((candidate, _) => Label(candidate is null ? "" : CandidateLabel(candidate)))
    };
    private readonly Button assign = SettingsUi.ActionButton(new() { Content = "Set model", IsEnabled = false }, ActionKind.Primary);
    private readonly Button clear = SettingsUi.ActionButton(new() { Content = "Clear override", IsEnabled = false });
    // Runtime process controls (start/stop/restart/estimate/online catalog refresh),
    // mirroring the terminal /m dashboard. Offered only when the agent session
    // exposes IRuntimeControlSession and the 3s status snapshot succeeded, so a
    // stale view never offers to start a model that may already be running.
    private readonly StackPanel runtimePanel = new() { Spacing = 6 };
    private readonly TextBlock runtimeResult = Label("");
    private readonly StackPanel catalogPanel = new() { Spacing = 6 };
    private readonly Button catalogRefresh = SettingsUi.ActionButton(new() { Content = "Refresh online catalog", IsEnabled = false });
    private readonly Dictionary<string, Wire.RuntimeInstance> runningByKey = new(StringComparer.Ordinal);
    private bool controlsReady;
    private bool controlling;
    private GeneralScope scope;
    private CancellationToken page;
    private int revision;
    private Row[]? rows;
    private LocalModelTiers? tiers;
    private bool tierEditable;
    private bool saving;
    private bool reading;

    public LocalModelsSettings(WorkspaceViewModel workspace, Action? openRuntime = null)
    {
        this.workspace = workspace;
        SettingsUi.Choice(tier, tier.Width);
        SettingsUi.Choice(model, model.Width);
        var tools = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 10 };
        Grid.SetColumn(runtime, 1);
        Grid.SetColumn(refresh, 2);
        tools.Children.Add(search);
        tools.Children.Add(runtime);
        tools.Children.Add(refresh);
        inventory.Bind(ListBox.BackgroundProperty, new DynamicResourceExtension("Surface"));
        inventory.Bind(ListBox.BorderBrushProperty, new DynamicResourceExtension("Line"));
        tierEditor.Children.Add(activeRuntime);
        tierEditor.Children.Add(tier);
        tierEditor.Children.Add(effectiveModel);
        tierEditor.Children.Add(model);
        tierEditor.Children.Add(SettingsUi.Flow(assign, clear));
        // RefreshAsync inserts the editor at index 1, below this heading.
        tierSection.Children.Add(SettingsUi.Heading("Open model tiers"));
        tierSection.Children.Add(tierStatus);
        var layout = SettingsUi.Page("Local models", "Inventory, runtime controls and the model for each open tier on the selected agent.",
            SettingsUi.Stack(10, SettingsUi.Heading("Inventory"), summary, tools, status, inventory, transferPanel, transferResult,
                runtimePanel, runtimeResult, catalogPanel),
            tierSection);
        if (openRuntime != null)
        {
            var configure = SettingsUi.ActionButton(new() { Content = "Configure runtime  →" });
            configure.HorizontalAlignment = HorizontalAlignment.Left;
            configure.Click += (_, _) => openRuntime();
            layout.Children.Add(configure);
        }
        Content = layout;
        inventory.SelectionChanged += (_, _) => { ShowTransfers(); ShowRuntimeControls(); };
        catalogRefresh.Click += async (_, _) =>
        {
            if (catalogRefresh.IsEnabled && Current() && scope.Session is IRuntimeControlSession service)
                await RefreshCatalog(service);
        };
        tier.SelectionChanged += (_, _) => ShowSlot();
        model.SelectionChanged += (_, _) => UpdateActions();
        assign.Click += async (_, _) => await ApplyTierAsync(false);
        clear.Click += async (_, _) => await ApplyTierAsync(true);
        search.TextChanged += (_, _) => Filter();
        runtime.SelectionChanged += (_, _) => Filter();
        refresh.Click += async (_, _) =>
        {
            if (refresh.IsEnabled && Current()) await RefreshAsync(page);
        };
    }

    private bool Current() => !page.IsCancellationRequested && !scope.Lifetime.IsCancellationRequested &&
        !scope.Viewing && scope.Matches(workspace.CaptureGeneralScope());

    public async Task RefreshAsync(CancellationToken token)
    {
        var read = ++revision;
        var captured = workspace.CaptureGeneralScope();
        targets.Clear();
        transferPanel.Children.Clear();
        transferResult.Text = "";
        runningByKey.Clear();
        controlsReady = false;
        runtimePanel.Children.Clear();
        runtimeResult.Text = "";
        rows = null;
        inventory.ItemsSource = null;
        summary.Text = "";
        reading = true;
        tiers = null;
        tierEditable = false;
        tier.SelectedIndex = -1;
        model.ItemsSource = null;
        tierSection.Children.Remove(tierEditor);
        tierStatus.Text = "Model tiers unavailable.";
        UpdateActions();
        status.Text = "Local models unavailable.";
        if (!scope.Matches(captured))
        {
            search.Text = "";
            runtime.SelectedIndex = 0;
        }
        scope = captured;
        page = token;
        bool StillCurrent() => read == revision && Current();
        try
        {
            if (!StillCurrent() || captured.Session is not ILocalModelsSession session) return;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token, captured.Lifetime);
            Wire.ListRuntimeModelsResponse? result = null;
            status.Text = "Reading models…";
            try
            {
                result = await session.ListRuntimeModelsAsync(request.Token).WaitAsync(request.Token);
                if (!StillCurrent()) return;
                var picks = result.RecommendedOpenModels.Values.Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal);
                rows = result.Models.Where(m => m.Acquisition is "" or "download")
                    .Select(m => {
                        var row = Project(m, picks.Contains(m.Id));
                        targets.Add(row, m.Clone());
                        return row;
                    }).OrderByDescending(r => r.Active)
                    .ThenByDescending(r => r.Recommended).ToArray();
                summary.Text = $"{rows.Length} models   ·   {rows.Count(r => r.Active)} active" +
                    (result.SystemRamBytes > 0 ? $"   ·   {Size(result.SystemRamBytes)} system RAM" : "");
                Filter();
            }
            catch (Exception error) when (LocalModelTiers.IsReadError(error))
            {
                if (StillCurrent()) status.Text = "Could not read local models. Try refreshing.";
            }

            // Snapshot the running instances (3s deadline in the session, mirroring the
            // terminal dashboard) so start/stop/restart offers rest on fresh state.
            if (StillCurrent() && captured.Session is IRuntimeControlSession controls)
            {
                try
                {
                    var snapshot = await controls.RuntimeStatusAsync(request.Token).WaitAsync(request.Token);
                    if (StillCurrent())
                    {
                        runningByKey.Clear();
                        foreach (var instance in snapshot.Instances)
                            if (instance.Runtime.Length > 0 && instance.ModelId.Length > 0 && instance.State != "stopped")
                                runningByKey[$"{instance.Runtime}\x1f{instance.ModelId}"] = instance;
                        controlsReady = true;
                    }
                }
                catch (Exception error) when (LocalModelTiers.IsReadError(error))
                {
                    // Without a fresh snapshot the process controls stay hidden.
                    if (StillCurrent()) controlsReady = false;
                }
            }

            if (!StillCurrent() || captured.Session is not IGeneralConfigSession config) return;
            try
            {
                tierStatus.Text = "Reading model tiers…";
                var loaded = await LocalModelTiers.ReadAsync(config, session, result, request.Token);
                if (!StillCurrent()) return;
                tiers = loaded;
                tierEditable = loaded?.Editable == true;
                tierStatus.Text = loaded switch
                {
                    null => "Model tiers are unavailable on this agent.",
                    { Editable: false } => "This agent does not accept model tier changes.",
                    _ => ""
                };
                if (loaded != null)
                {
                    activeRuntime.Text = $"Active runtime: {loaded.Runtime}";
                    tierSection.Children.Insert(1, tierEditor);
                    tier.SelectedIndex = 0;
                }
            }
            catch (Exception error) when (LocalModelTiers.IsReadError(error))
            {
                if (StillCurrent()) tierStatus.Text = "Could not read model tiers. Inventory is still available when supported.";
            }
        }
        finally
        {
            if (read == revision)
            {
                reading = false;
                UpdateActions();
                ShowRuntimeControls();
                ShowCatalogRefresh();
            }
        }
    }

    private void ShowRuntimeControls()
    {
        runtimePanel.Children.Clear();
        if (!(Current() && !reading && !saving && controlsReady && !scope.Viewing &&
            inventory.SelectedItem is Row row && scope.Session is IRuntimeControlSession &&
            rows is { } current && targets.TryGetValue(row, out var target) && target.Id.Length > 0 &&
            target.Runtime.Length > 0 && target.DownloadState.Equals("downloaded", StringComparison.OrdinalIgnoreCase)))
        {
            UpdateActions();
            return;
        }
        var running = runningByKey.TryGetValue($"{target.Runtime}\x1f{target.Id}", out var instance) ? instance : null;
        var buttons = new List<Button>();
        if (running is null)
        {
            var start = SettingsUi.ActionButton(new() { Content = "Start server" }, ActionKind.Primary);
            start.Click += async (_, _) => await RunControl(start,
                (service, token) => service.StartModelAsync(target.Runtime, target.Id, token));
            buttons.Add(start);
        }
        else
        {
            if (running.State != "stopped" && running.Id.Length > 0)
            {
                var stop = SettingsUi.ActionButton(new() { Content = "Stop server" }, ActionKind.Danger);
                stop.Click += async (_, _) => await RunControl(stop,
                    (service, token) => service.StopModelAsync(running.Id, token));
                buttons.Add(stop);
            }
            if (running.Runtime.Length > 0 && running.ModelId.Length > 0)
            {
                var restart = SettingsUi.ActionButton(new() { Content = "Restart server" });
                restart.Click += async (_, _) => await RunControl(restart, (service, token) =>
                    service.RestartModelAsync(running.Id, running.Runtime, target.Id, token));
                buttons.Add(restart);
            }
        }
        if (buttons.Count == 0)
        {
            UpdateActions();
            return;
        }
        var prompt = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var button in buttons) prompt.Children.Add(button);
        runtimePanel.Children.Add(prompt);
        UpdateActions();
    }

    private void ShowCatalogRefresh()
    {
        catalogPanel.Children.Clear();
        catalogPanel.Children.Add(catalogRefresh);
        UpdateActions();
    }

    private async Task RunControl(Button button, Func<IRuntimeControlSession, CancellationToken, Task> action)
    {
        if (button.Parent is not StackPanel prompt || !prompt.Children.Contains(button) ||
            !(Current() && !reading && !saving && controlsReady) ||
            scope.Session is not IRuntimeControlSession service) return;
        var write = revision;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(page, scope.Lifetime);
        controlling = true;
        runtimePanel.Children.Clear();
        runtimeResult.Text = "Waiting for the agent…";
        UpdateActions();
        try
        {
            await action(service, request.Token).WaitAsync(request.Token);
            if (write != revision) return;
            runtimeResult.Text = "The agent confirmed the change. Refresh to verify the inventory.";
        }
        catch (Exception error) when (LocalModelTiers.IsReadError(error))
        {
            if (write == revision)
                runtimeResult.Text = "Could not complete the action. It may have been applied. Refresh before trying again.";
        }
        finally
        {
            controlling = false;
            UpdateActions();
        }
        await RefreshAsync(page);
    }

    private async Task RefreshCatalog(IRuntimeControlSession service)
    {
        if (!(Current() && !reading && !saving)) return;
        var write = revision;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(page, scope.Lifetime);
        controlling = true;
        catalogRefresh.IsEnabled = false;
        UpdateActions();
        status.Text = "Refreshing online catalog…";
        try
        {
            var ok = await service.RefreshCatalogAsync(request.Token).WaitAsync(request.Token);
            if (write != revision) return;
            status.Text = ok ? "The agent refreshed the online catalog. Refresh the inventory to see it." :
                "The agent could not refresh the online catalog. Try again later.";
        }
        catch (Exception error) when (LocalModelTiers.IsReadError(error))
        {
            if (write == revision)
                status.Text = "Could not refresh the online catalog. Try again later.";
        }
        finally
        {
            controlling = false;
            UpdateActions();
        }
    }

    private void ShowSlot()
    {
        if (tiers is { } snapshot && tier.SelectedItem is LocalModelTiers.Slot slot)
        {
            var effective = snapshot.Effective(slot);
            var candidates = snapshot.Candidates(slot);
            var matching = candidates.FirstOrDefault(c => c.Value == effective || c.Id != "" && c.Id == effective);
            effectiveModel.Text = "Effective model: " + (effective == "" ? "—" : SafeName(matching?.Value ?? effective));
            model.ItemsSource = candidates.Where(c => SafeName(c.Value) == c.Value).ToArray();
            model.PlaceholderText = model.ItemCount == 0 ? "No selectable downloaded models" : "Choose a downloaded model";
        }
        else
        {
            effectiveModel.Text = "";
            model.ItemsSource = null;
        }
        model.SelectedIndex = -1;
        UpdateActions();
    }

    private void UpdateActions()
    {
        var current = Current() && scope.Session is ILocalModelsSession;
        refresh.IsEnabled = current && !reading && !saving;
        transferPanel.IsEnabled = refresh.IsEnabled;
        tier.IsEnabled = current && !reading && !saving && tiers != null;
        var editable = tier.IsEnabled && tierEditable && tier.SelectedItem is LocalModelTiers.Slot &&
            scope.Session is IGeneralConfigSession;
        clear.IsEnabled = editable;
        model.IsEnabled = editable && model.ItemCount > 0;
        assign.IsEnabled = model.IsEnabled && model.SelectedItem is LocalModelTiers.Candidate;
        var live = current && !reading && !saving && !controlling && controlsReady && scope.Session is IRuntimeControlSession;
        foreach (Button button in runtimePanel.Children.OfType<Button>()) button.IsEnabled = live;
        catalogRefresh.IsEnabled = current && !reading && !saving && !controlling && scope.Session is IRuntimeControlSession;
    }

    private async Task ApplyTierAsync(bool clearing)
    {
        if (!(clearing ? clear : assign).IsEnabled || !Current() || reading || saving || !tierEditable ||
            tiers is not { } snapshot || tier.SelectedItem is not LocalModelTiers.Slot slot ||
            scope.Session is not IGeneralConfigSession config ||
            scope.Session is not ILocalModelsSession session) return;
        var candidate = clearing ? null : model.SelectedItem as LocalModelTiers.Candidate;
        if (!clearing && candidate == null) return;
        var write = revision;
        bool StillCurrent() => write == revision && Current();
        bool ChoiceStillCurrent() => StillCurrent() && ReferenceEquals(tiers, snapshot) &&
            Equals(tier.SelectedItem, slot) && (clearing || Equals(model.SelectedItem, candidate));
        using var request = CancellationTokenSource.CreateLinkedTokenSource(page, scope.Lifetime);
        saving = true;
        UpdateActions();
        tierStatus.Text = "Checking and verifying model tier…";
        try
        {
            var result = await snapshot.ApplyAsync(config, session, slot, candidate, ChoiceStillCurrent, request.Token);
            if (!StillCurrent()) return;
            tierEditable = result.Outcome is LocalModelTiers.Outcome.Saved or LocalModelTiers.Outcome.ClearAccepted;
            if (result.Readback is { } readback)
            {
                tiers = readback;
                ShowSlot();
            }
            tierStatus.Text = result.Outcome switch
            {
                LocalModelTiers.Outcome.Saved => "Model tier saved and verified.",
                LocalModelTiers.Outcome.ClearAccepted => "Agent accepted the clear request. Read-back shows the effective model, not whether an override exists.",
                LocalModelTiers.Outcome.Stale => "The runtime, tier or downloaded model changed. Refresh and choose again.",
                LocalModelTiers.Outcome.Refused => "The agent did not accept the change. Refresh before editing again.",
                _ => "Read-back did not confirm the change. Refresh before editing again."
            };
        }
        catch (Exception error) when (LocalModelTiers.IsReadError(error))
        {
            if (StillCurrent())
            {
                tierEditable = false;
                tierStatus.Text = "Could not confirm the change. It may have been applied. Refresh before editing again.";
            }
        }
        finally
        {
            saving = false;
            UpdateActions();
        }
    }

    private static string CandidateLabel(LocalModelTiers.Candidate candidate) =>
        $"{SafeName(candidate.Value)}   ·   {EngineName(candidate.Runtime)}";

    private void Filter()
    {
        if (rows == null || !Current()) return;
        var query = search.Text?.Trim() ?? "";
        var matches = rows.Where(row => (runtime.SelectedIndex <= 0 || Equals(runtime.SelectedItem, row.Runtime)) &&
            row.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        inventory.SelectedIndex = -1;
        inventory.ItemsSource = matches;
        status.Text = rows.Length == 0 ? "No local models available." : matches.Length == 0 ? "No matching models." :
            $"Showing {matches.Length} of {rows.Length}";
    }

    private static string EngineName(string runtime) => runtime switch
    {
        "ollama" => "Ollama", "llama_server" => "llama.cpp", "mistralrs" => "Mistral.rs", _ => "Other"
    };

    private static Row Project(Wire.RuntimeModel model, bool recommended)
    {
        var engine = EngineName(model.Runtime);
        var state = model.DownloadState switch
        {
            "downloaded" => "Downloaded", "not_downloaded" => "Not downloaded", "downloading" => "Downloading",
            "failed" => "Download failed", "cancelled" => "Cancelled", _ => "Unknown"
        };
        var bytes = model.SizeBytes > 0 ? model.SizeBytes : model.DownloadTotalBytes;
        if (model.DownloadState == "downloading" && model.DownloadedBytes > 0)
            state += $" · {Size(model.DownloadedBytes)} received";
        var details = engine + (bytes > 0 ? $"   ·   {Size(bytes)}" : "");
        if (bytes > 0 && model.KvBytesPerToken > 0 && model.MaxContextTokens > 0)
        {
            var context = Math.Min(4096L, model.MaxContextTokens);
            var estimate = bytes + (double)context * model.KvBytesPerToken;
            details += $"   ·   ~{Size(estimate)} RAM at {context} tokens (weights + KV)";
        }
        return new(SafeName(model.DisplayName), engine, details, state, model.Active, recommended);
    }

    // Never fall back to a path-bearing inventory ID or bind wire objects to controls.
    private static string SafeName(string name) => name.Length is > 0 and <= 96 &&
        Regex.IsMatch(name, @"\A[\p{L}\p{N}][\p{L}\p{N} ._()+:-]*\z") &&
        !Regex.IsMatch(name, @"(?i)bearer|token|password|secret|api[ _-]?key|sk-|hf_|gh[pousr]_|https?:|www\.|[a-z0-9]\.[a-z]{2,}\b|[a-z0-9]{32}")
        ? name : "Unnamed model";

    private static string Size(double bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824:0.#} GiB",
        >= 1048576 => $"{bytes / 1048576:0.#} MiB",
        >= 1024 => $"{bytes / 1024:0.#} KiB",
        _ => $"{bytes:0} B"
    };

    private static TextBlock Label(string value, double size = 13, string ink = "Muted")
    {
        var label = new TextBlock { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap };
        label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(ink));
        return label;
    }

    private static Control ModelCard(Row row)
    {
        var body = new StackPanel { Spacing = 4, Margin = new Thickness(6), Children = {
            Label(row.Name, 16, "Body"), Label(row.Details) } };
        var state = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0) };
        if (row.Active) state.Children.Add(Label("Active", 13, "Cyan"));
        if (row.Recommended) state.Children.Add(Label("Recommended", 13, "Cyan"));
        state.Children.Add(Label(row.State));
        // Enabled by default; RequestEstimate re-validates Current(), the session
        // capability and the downloaded state at click time, so a stale or
        // read-only page simply ignores the click.
        var estimate = SettingsUi.ActionButton(new()
        {
            Content = "Estimate RAM",
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 6, 0, 0)
        });
        estimate.Click += async (_, _) =>
        {
            var page = estimate.GetVisualAncestors().OfType<LocalModelsSettings>().FirstOrDefault();
            if (page != null) await page.RequestEstimate(estimate, row);
        };
        state.Children.Add(estimate);
        Grid.SetColumn(state, 1);
        return new Grid { ColumnDefinitions = new("*,Auto"), Children = { body, state } };
    }

    private async Task RequestEstimate(Button button, Row row)
    {
        if (!(button.Parent is StackPanel state && state.Children.Contains(button)) ||
            !(Current() && scope.Session is IRuntimeControlSession service && rows is { } current &&
            targets.TryGetValue(row, out var target) && target.Id.Length > 0 &&
            target.Runtime.Length > 0 && target.DownloadState.Equals("downloaded", StringComparison.OrdinalIgnoreCase)))
            return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(page, scope.Lifetime);
        button.IsEnabled = false;
        status.Text = "Estimating RAM…";
        try
        {
            var estimate = await service.EstimateRamAsync(target, request.Token)
                .WaitAsync(request.Token);
            if (estimate.Error.Length > 0)
            {
                if (Current()) status.Text = "No RAM estimate available for this model.";
                return;
            }
            var context = Math.Min(4096L, estimate.MaxContextTokens > 0 ? estimate.MaxContextTokens : 4096L);
            var total = estimate.WeightsBytes + estimate.WeightsBytes / 20 + 536870912 + context * estimate.KvBytesPerToken;
            if (estimate.KvBytesPerToken > 0 && estimate.WeightsBytes > 0)
                status.Text = $"Estimated RAM: ~{Size(total)} at {context} tokens" +
                    (estimate.SystemRamBytes > 0 ? $" of {Size(estimate.SystemRamBytes)} system RAM" : "");
            else
                status.Text = "No RAM estimate available for this model.";
        }
        catch (Exception error) when (LocalModelTiers.IsReadError(error))
        {
            if (Current()) status.Text = "Could not read the RAM estimate. Try again.";
        }
        finally
        {
            button.IsEnabled = Current();
        }
    }
}
