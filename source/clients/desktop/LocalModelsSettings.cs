using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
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
    private readonly TextBox search = new() { PlaceholderText = "Search models", MaxLength = 100 };
    private readonly ComboBox runtime = new() { ItemsSource = new[] { "All runtimes", "Ollama", "llama.cpp", "Mistral.rs", "Other" }, SelectedIndex = 0 };
    private readonly Button refresh = new() { Content = "Refresh", IsEnabled = false };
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
        PlaceholderText = "Open tier", ItemsSource = LocalModelTiers.Slots,
        ItemTemplate = new FuncDataTemplate<LocalModelTiers.Slot>((slot, _) => Label(slot?.Label ?? ""))
    };
    private readonly ComboBox model = new()
    {
        PlaceholderText = "Choose a downloaded model", MaxDropDownHeight = 320,
        ItemTemplate = new FuncDataTemplate<LocalModelTiers.Candidate>((candidate, _) => Label(candidate is null ? "" : CandidateLabel(candidate)))
    };
    private readonly Button assign = new() { Content = "Set model", IsEnabled = false };
    private readonly Button clear = new() { Content = "Clear override", IsEnabled = false };
    private GeneralScope scope;
    private CancellationToken page;
    private int revision;
    private Row[]? rows;
    private LocalModelTiers? tiers;
    private bool tierEditable;
    private bool saving;
    private bool reading;

    public LocalModelsSettings(WorkspaceViewModel workspace)
    {
        this.workspace = workspace;
        var tools = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 10 };
        Grid.SetColumn(runtime, 1);
        Grid.SetColumn(refresh, 2);
        tools.Children.Add(search);
        tools.Children.Add(runtime);
        tools.Children.Add(refresh);
        inventory.Bind(ListBox.BackgroundProperty, new DynamicResourceExtension("Surface"));
        inventory.Bind(ListBox.BorderBrushProperty, new DynamicResourceExtension("Line"));
        runtime.Bind(ComboBox.BackgroundProperty, new DynamicResourceExtension("Deep"));
        runtime.Bind(ComboBox.ForegroundProperty, new DynamicResourceExtension("Body"));
        tierEditor.Children.Add(activeRuntime);
        tierEditor.Children.Add(tier);
        tierEditor.Children.Add(effectiveModel);
        tierEditor.Children.Add(model);
        tierEditor.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { assign, clear } });
        tierSection.Children.Add(Label("Open model tiers", 18, "Body"));
        tierSection.Children.Add(tierStatus);
        Content = new StackPanel { Spacing = 14, Children = {
            Label("Local models", 24, "Body"), Label("Inventory and open model tiers on the selected agent"),
            summary, tools, status, inventory, transferPanel, transferResult, tierSection } };
        inventory.SelectionChanged += (_, _) => ShowTransfers();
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

            if (!StillCurrent() || captured.Session is not IGeneralConfigSession config) return;
            try
            {
                tierStatus.Text = "Reading model tiers…";
                var loaded = await LocalModelTiers.ReadAsync(config, session, result, request.Token);
                if (!StillCurrent()) return;
                tiers = loaded;
                tierEditable = !config.IsPinned;
                tierStatus.Text = loaded == null ? "Model tiers are unavailable on this agent." : config.IsPinned
                    ? "Model tiers are read-only on pinned connections." : "";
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
            }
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
            scope.Session is IGeneralConfigSession { IsPinned: false };
        clear.IsEnabled = editable;
        model.IsEnabled = editable && model.ItemCount > 0;
        assign.IsEnabled = model.IsEnabled && model.SelectedItem is LocalModelTiers.Candidate;
    }

    private async Task ApplyTierAsync(bool clearing)
    {
        if (!(clearing ? clear : assign).IsEnabled || !Current() || reading || saving || !tierEditable ||
            tiers is not { } snapshot || tier.SelectedItem is not LocalModelTiers.Slot slot ||
            scope.Session is not IGeneralConfigSession { IsPinned: false } config ||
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
        Grid.SetColumn(state, 1);
        return new Grid { ColumnDefinitions = new("*,Auto"), Children = { body, state } };
    }
}
