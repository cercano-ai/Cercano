using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Grpc.Core;
using Routes = Agent.RoutingAssignments;

namespace Cercano.Desktop;

public sealed class RoutingSettings : UserControl, ISettingsPage
{
    private readonly WorkspaceViewModel workspace;
    private readonly TextBlock status = Text("");
    private readonly TextBlock validation = Text("", 14, "Error");
    private readonly Button save = new() { Content = "Save routing", IsEnabled = false };
    private readonly Button refresh = new() { Content = "Refresh", IsEnabled = false };
    private readonly StackPanel editor = new() { Spacing = 14 };
    private GeneralScope scope;
    private CancellationTokenSource? visit;
    private Routes? expected, draft;
    private bool busy;

    public RoutingSettings(WorkspaceViewModel workspace)
    {
        this.workspace = workspace;
        Content = Stack(Text("Routing", 24, "Strong"),
            Text("Assign accounts to tiers, then choose a tier and model quality for each task."),
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { save, refresh } },
            status, validation, editor);
        save.Click += async (_, _) => await RunAsync(true);
        refresh.Click += async (_, _) => await RunAsync(false);
        DetachedFromVisualTree += (_, _) => Stop();
    }

    private void Stop()
    {
        workspace.PropertyChanged -= Changed;
        var previous = visit;
        visit = null;
        previous?.Cancel();
        previous?.Dispose();
        Clear("Refresh to load routing.");
    }

    private void Clear(string message)
    {
        expected = draft = null;
        busy = save.IsEnabled = refresh.IsEnabled = false;
        status.Text = message;
        validation.Text = "";
        editor.Children.Clear();
    }

    private void Changed(object? sender, PropertyChangedEventArgs args)
    {
        if (!scope.Matches(workspace.CaptureGeneralScope())) Stop();
    }

    public async Task RefreshAsync(CancellationToken token)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(() => RefreshAsync(token));
            return;
        }
        Stop();
        scope = workspace.CaptureGeneralScope();
        if (scope.Viewing || scope.Session is not IRoutingSession || scope.Lifetime.IsCancellationRequested || token.IsCancellationRequested)
        {
            status.Text = "Routing unavailable on this connection.";
            return;
        }
        var current = visit = CancellationTokenSource.CreateLinkedTokenSource(token, scope.Lifetime);
        workspace.PropertyChanged += Changed;
        current.Token.Register(() => Dispatcher.UIThread.Post(() => { if (visit == current) Stop(); }));
        await RunAsync(false);
    }

    private bool Current => visit is { IsCancellationRequested: false } && scope.Matches(workspace.CaptureGeneralScope());

    private async Task RunAsync(bool write)
    {
        if (busy || !Current || scope.Session is not IRoutingSession session) return;
        var current = visit;
        var token = current!.Token;
        bool Active() => visit == current && Current;
        if (write && (!save.IsEnabled || session.IsPinned || draft == null || expected == null || Problem(draft) != "")) return;
        busy = true;
        editor.IsEnabled = save.IsEnabled = refresh.IsEnabled = false;
        status.Text = write ? "Saving routing…" : "Loading routing…";
        var message = "";
        try
        {
            if (write)
            {
                message = await session.SaveRoutesAsync(expected!.Clone(), draft!.Clone(), token).WaitAsync(token);
                if (!Active()) return;
                status.Text = message;
            }
            var snapshot = await session.ReadRoutesAsync(token).WaitAsync(token);
            if (!Active()) return;
            if (snapshot.Assignments == null) throw new InvalidOperationException();
            expected = snapshot.Assignments.Clone();
            draft = expected.Clone();
            Render(draft, snapshot.Profiles.Select(p => p.Name).Where(n => n.Length != 0).Distinct().ToArray());
            status.Text = session.IsPinned ? "Routing is read-only on pinned connections." : message;
        }
        catch (Exception error) when (error is RpcException or IOException or InvalidOperationException or OperationCanceledException or NotSupportedException)
        {
            if (Active()) Clear((message.Length > 0 ? message + " " : write ? "Save not confirmed. " : "") +
                "Could not load routing. Refresh to try again.");
        }
        finally
        {
            if (Active())
            {
                busy = false;
                refresh.IsEnabled = true;
                editor.IsEnabled = !session.IsPinned;
                ValidateDraft();
            }
        }
    }

    private static IEnumerable<string> Backups(Routes routes) => routes.PrimaryBackups.Count > 0
        ? routes.PrimaryBackups : routes.PrimaryBackup == "" ? [] : [routes.PrimaryBackup];

    // Ordered secondary backups mirror the primary tier: the repeated field wins when present and
    // the scalar mirrors the first entry for older clients (see RoutingAssignments in agent.proto).
    private static IEnumerable<string> SecondaryBackups(Routes routes) => routes.SecondaryBackups.Count > 0
        ? routes.SecondaryBackups : routes.SecondaryBackup == "" ? [] : [routes.SecondaryBackup];

    private static string Problem(Routes routes)
    {
        if (routes.SecondaryRedirect == "local" && routes.LocalRedirect == "secondary" ||
            routes.SecondaryRedirect == "secondary" || routes.LocalRedirect == "local")
            return "Redirects would create a loop. Choose another tier.";
        var names = new HashSet<string> { routes.Primary };
        if (Backups(routes).Any(name => name == "" || !names.Add(name)))
            return "Choose different accounts for a tier and each of its backups.";
        var secondaries = new HashSet<string> { routes.Secondary };
        if (SecondaryBackups(routes).Any(name => name == "" || !secondaries.Add(name)))
            return "Choose different accounts for a tier and each of its backups.";
        return "";
    }

    private void ValidateDraft()
    {
        validation.Text = draft == null ? "" : Problem(draft);
        validation.IsVisible = validation.Text != "";
        save.IsEnabled = !busy && Current && editor.IsEnabled && validation.Text == "" && draft != null && !draft.Equals(expected);
    }

    // Stable task keys from config.TaskDefinitions. Empty values inherit agent defaults;
    // never materialize defaults or replace unknown task/assignment data on unrelated edits.
    private static readonly (string Key, string Label)[] Tasks = [
        ("chat", "Chat"), ("compaction", "Compaction & recap"), ("dispatch", "Default dispatch"),
        ("reconnaissance", "Reconnaissance"), ("mechanical_development", "Mechanical development"),
        ("investigation", "Investigation"), ("implementation", "Implementation"), ("review", "Review"),
        ("research", "Research"), ("git_land", "Git land"), ("watchdog", "Watchdog")
    ];

    private void Render(Routes routes, string[] names)
    {
        editor.Children.Clear();
        ComboBox Pick(string label, string value, string[] options, string[] labels, Action<string> set)
        {
            if (!options.Contains(value))
            {
                options = [.. options, value];
                labels = [.. labels, value + " (unavailable)"];
            }
            var box = new ComboBox { ItemsSource = labels, SelectedIndex = Array.IndexOf(options, value),
                HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(box, label);
            box.SelectionChanged += (_, _) =>
            {
                if (draft != routes || busy || !Current || !editor.IsEnabled || box.SelectedIndex < 0) return;
                set(options[box.SelectedIndex]);
                ValidateDraft();
            };
            return box;
        }
        ComboBox Account(string label, string value, Action<string> set) =>
            Pick(label, value, ["", .. names], ["None", .. names], set);
        editor.Children.Add(Columns(
            Card(Text("1: Primary", 16, "Strong"), Account("Primary", routes.Primary, v => routes.Primary = v)),
            Card(Text("2: Secondary", 16, "Strong"), Account("Secondary", routes.Secondary, v => routes.Secondary = v)),
            Card(Text("3: Local", 16, "Strong"), Text("Configured in Runtime"))));

        var rows = Stack(Columns(Text("TASK"), Text("MODEL TIER"), Text("QUALITY")));
        foreach (var (key, label) in Tasks)
        {
            var assignment = routes.Tasks.TryGetValue(key, out var saved) ? saved : new Agent.TaskModelAssignment();
            void Update()
            {
                if (assignment.CalculateSize() == 0 && !expected!.Tasks.ContainsKey(key)) routes.Tasks.Remove(key);
                else routes.Tasks[key] = assignment;
            }
            rows.Children.Add(Columns(Text(label, 15, "Strong"),
                Pick(label + " tier", assignment.Destination, ["", "primary", "secondary", "local"],
                    ["Default", "1: Primary", "2: Secondary", "3: Local"], v => { assignment.Destination = v; Update(); }),
                Pick(label + " quality", assignment.Quality, ["", "premium", "standard", "economy"],
                    ["Default", "Premium", "Standard", "Light"], v => { assignment.Quality = v; Update(); })));
        }
        foreach (var (key, value) in routes.Tasks.Where(pair => !Tasks.Any(t => t.Key == pair.Key)))
            rows.Children.Add(Columns(Text(key + " (read-only)"), Text(value.Destination), Text(value.Quality)));
        var reset = new Button { Content = "Reset task defaults" };
        reset.Click += (_, _) =>
        {
            if (!Current || busy || !editor.IsEnabled || draft != routes) return;
            foreach (var (key, _) in Tasks)
            {
                if (!routes.Tasks.TryGetValue(key, out var assignment)) continue;
                assignment.Destination = assignment.Quality = "";
                if (assignment.CalculateSize() == 0) routes.Tasks.Remove(key);
            }
            Render(routes, names);
            ValidateDraft();
        };
        editor.Children.Add(Columns(Text("Task routing", 14, "Gold"), reset));
        editor.Children.Add(Card(rows));

        var backups = Stack();
        void ShowBackups()
        {
            backups.Children.Clear();
            var order = Backups(routes).ToList();
            order.Add("");
            for (var i = 0; i < order.Count; i++)
            {
                var index = i;
                var label = $"Primary backup {i + 1}";
                backups.Children.Add(Columns(Text(label), Account(label, order[i], value =>
                {
                    order[index] = value;
                    routes.PrimaryBackups.Clear();
                    routes.PrimaryBackups.AddRange(order.Where(n => n != ""));
                    routes.PrimaryBackup = routes.PrimaryBackups.FirstOrDefault() ?? "";
                    ShowBackups();
                })));
            }
        }
        ShowBackups();
        var secondaryBackups = Stack();
        void ShowSecondaryBackups()
        {
            secondaryBackups.Children.Clear();
            var order = SecondaryBackups(routes).ToList();
            order.Add("");
            for (var i = 0; i < order.Count; i++)
            {
                var index = i;
                var label = $"Secondary backup {i + 1}";
                secondaryBackups.Children.Add(Columns(Text(label), Account(label, order[i], value =>
                {
                    order[index] = value;
                    routes.SecondaryBackups.Clear();
                    routes.SecondaryBackups.AddRange(order.Where(n => n != ""));
                    routes.SecondaryBackup = routes.SecondaryBackups.FirstOrDefault() ?? "";
                    ShowSecondaryBackups();
                })));
            }
        }
        ShowSecondaryBackups();
        editor.Children.Add(Text("Backup accounts · tried in order", 14, "Gold"));
        editor.Children.Add(Card(backups, secondaryBackups));
        editor.Children.Add(Text("Redirects", 14, "Gold"));
        editor.Children.Add(Card(Text("Redirects apply to every task assigned to that tier."),
            Columns(Text("Secondary"), Pick("Secondary redirect", routes.SecondaryRedirect, ["", "primary", "local"],
                ["No redirect", "Primary", "Local"], v => routes.SecondaryRedirect = v)),
            Columns(Text("Local"), Pick("Local redirect", routes.LocalRedirect, ["", "primary", "secondary"],
                ["No redirect", "Primary", "Secondary"], v => routes.LocalRedirect = v))));
    }

    private static TextBlock Text(string value, double size = 14, string color = "Muted")
    {
        var text = new TextBlock { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center };
        text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(color));
        return text;
    }

    private static StackPanel Stack(params Control[] children)
    {
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.AddRange(children);
        return stack;
    }

    private static Border Card(params Control[] children)
    {
        var card = new Border { Padding = new(14), CornerRadius = new(7), Child = Stack(children) };
        card.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Surface"));
        return card;
    }

    private static Grid Columns(params Control[] children)
    {
        var grid = new Grid { ColumnDefinitions = new(children.Length == 3 ? "*,12,*,12,*" : "*,12,*") };
        for (var i = 0; i < children.Length; i++)
        {
            Grid.SetColumn(children[i], i * 2);
            grid.Children.Add(children[i]);
        }
        return grid;
    }
}
