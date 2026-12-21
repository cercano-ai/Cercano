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

public sealed class LocalModelsSettings : UserControl, ISettingsPage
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
    private GeneralScope scope;
    private CancellationToken page;
    private int revision;
    private Row[]? rows;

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
        Content = new StackPanel { Spacing = 14, Children = {
            Label("Local models", 24, "Body"), Label("Read-only inventory on the selected agent"),
            summary, tools, status, inventory } };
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
        rows = null;
        inventory.ItemsSource = null;
        summary.Text = "";
        refresh.IsEnabled = false;
        status.Text = "Local models unavailable.";
        if (!scope.Matches(captured))
        {
            search.Text = "";
            runtime.SelectedIndex = 0;
        }
        scope = captured;
        page = token;
        if (!Current() || captured.Session is not ILocalModelsSession session) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, captured.Lifetime);
        status.Text = "Reading models…";
        try
        {
            var result = await session.ListRuntimeModelsAsync(request.Token);
            if (read != revision || !Current()) return;
            var picks = result.RecommendedOpenModels.Values.Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal);
            rows = result.Models.Where(m => m.Acquisition is "" or "download")
                .Select(m => Project(m, picks.Contains(m.Id))).OrderByDescending(r => r.Active)
                .ThenByDescending(r => r.Recommended).ToArray();
            summary.Text = $"{rows.Length} models   ·   {rows.Count(r => r.Active)} active" +
                (result.SystemRamBytes > 0 ? $"   ·   {Size(result.SystemRamBytes)} system RAM" : "");
            Filter();
        }
        catch (Exception e) when (e is RpcException or IOException or OperationCanceledException or InvalidOperationException)
        {
            if (read == revision && Current()) status.Text = "Could not read local models. Try refreshing.";
        }
        finally
        {
            if (read == revision) refresh.IsEnabled = Current();
        }
    }

    private void Filter()
    {
        if (rows == null || !Current()) return;
        var query = search.Text?.Trim() ?? "";
        var matches = rows.Where(row => (runtime.SelectedIndex <= 0 || Equals(runtime.SelectedItem, row.Runtime)) &&
            row.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        inventory.ItemsSource = matches;
        status.Text = rows.Length == 0 ? "No local models available." : matches.Length == 0 ? "No matching models." :
            $"Showing {matches.Length} of {rows.Length}";
    }

    private static Row Project(Wire.RuntimeModel model, bool recommended)
    {
        var engine = model.Runtime switch { "ollama" => "Ollama", "llama_server" => "llama.cpp", "mistralrs" => "Mistral.rs", _ => "Other" };
        var state = model.DownloadState switch
        {
            "downloaded" => "Downloaded", "not_downloaded" => "Not downloaded", "downloading" => "Downloading",
            "failed" => "Download failed", "cancelled" => "Cancelled", _ => "Unknown"
        };
        var bytes = model.SizeBytes > 0 ? model.SizeBytes : model.DownloadTotalBytes;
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
