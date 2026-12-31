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
using static Cercano.Desktop.SettingsUi;

namespace Cercano.Desktop;

public sealed class RoutingSettings : UserControl, ISettingsPage
{
    private readonly WorkspaceViewModel workspace;
    private readonly Action? openRuntime;
    private readonly TextBlock status = Text("");
    private readonly TextBlock validation = Text("", 14, "Error");
    private readonly Button save = ActionButton(new() { Content = "Save routing", IsEnabled = false }, ActionKind.Primary);
    private readonly Button refresh = ActionButton(new() { Content = "Refresh", IsEnabled = false });
    private readonly StackPanel editor = new() { Spacing = 26 };
    private GeneralScope scope;
    private CancellationTokenSource? visit;
    private Routes? expected, draft;
    private bool busy;

    public RoutingSettings(WorkspaceViewModel workspace, Action? openRuntime = null)
    {
        this.workspace = workspace;
        this.openRuntime = openRuntime;
        Content = Page("Routing", "Assign an account to each tier, then choose the tier and model quality for each task.",
            Stack(10, Flow(save, refresh), status, validation), editor);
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
        if (write && (!save.IsEnabled || draft == null || expected == null || Problem(draft) != "")) return;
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
            accountLabels = snapshot.Profiles.Where(p => p.ProfileLabel.Length != 0).DistinctBy(p => p.Name)
                .ToDictionary(p => p.Name, p => p.ProfileLabel);
            Render(draft, snapshot.Profiles.Select(p => p.Name).Where(n => n.Length != 0).Distinct().ToArray());
            status.Text = message;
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
                editor.IsEnabled = true;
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
        ("chat", "Chat"), ("compaction", "Compaction & recap"), ("project_organizer", "Project organizer"),
        ("dispatch", "Default dispatch"),
        ("reconnaissance", "Reconnaissance"), ("mechanical_development", "Mechanical development"),
        ("investigation", "Investigation"), ("implementation", "Implementation"), ("review", "Review"),
        ("research", "Research"), ("git_land", "Git land"), ("watchdog", "Watchdog")
    ];

    // Renamed accounts keep their profile name as the saved route value.
    private Dictionary<string, string> accountLabels = [];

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
            var box = Choice(new ComboBox { ItemsSource = labels, SelectedIndex = Array.IndexOf(options, value) });
            box.Width = double.NaN;
            box.HorizontalAlignment = HorizontalAlignment.Stretch;
            AutomationProperties.SetName(box, label);
            box.SelectionChanged += (_, _) =>
            {
                if (draft != routes || busy || !Current || !editor.IsEnabled || box.SelectedIndex < 0) return;
                set(options[box.SelectedIndex]);
                ValidateDraft();
            };
            return box;
        }
        // "local" is the reserved account name for the open runtime; it is never a cloud profile.
        var accounts = names.Where(name => name != "local").ToArray();
        ComboBox Account(string label, string value, Action<string> set) =>
            Pick(label, value, ["", .. accounts, "local"], ["None", .. accounts.Select(name => accountLabels.GetValueOrDefault(name, name)), "Local (open runtime)"], set);
        editor.Children.Add(Spread(
            Slot("1:", "Primary", Account("Primary", routes.Primary, v => routes.Primary = v)),
            Slot("2:", "Secondary", Account("Secondary", routes.Secondary, v => routes.Secondary = v)),
            Slot("3:", "Local", LocalRuntime())));

        var rows = Stack(0, TaskRow(Label("TASK", "Muted", 11), Label("MODEL TIER", "Muted", 11), Label("QUALITY", "Muted", 11), false));
        foreach (var (key, label) in Tasks)
        {
            var assignment = routes.Tasks.TryGetValue(key, out var saved) ? saved : new Agent.TaskModelAssignment();
            void Update()
            {
                if (assignment.CalculateSize() == 0 && !expected!.Tasks.ContainsKey(key)) routes.Tasks.Remove(key);
                else routes.Tasks[key] = assignment;
            }
            rows.Children.Add(TaskRow(Text(label, 15, "Body"),
                Pick(label + " tier", assignment.Destination, ["", "primary", "secondary", "local"],
                    ["Default", "1: Primary", "2: Secondary", "3: Local"], v => { assignment.Destination = v; Update(); }),
                Pick(label + " quality", assignment.Quality, ["", "premium", "standard", "economy"],
                    ["Default", "Premium", "Standard", "Light"], v => { assignment.Quality = v; Update(); })));
        }
        foreach (var (key, value) in routes.Tasks.Where(pair => !Tasks.Any(t => t.Key == pair.Key)))
            rows.Children.Add(TaskRow(Text(key + " (read-only)"), Text(value.Destination), Text(value.Quality)));
        var reset = ActionButton(new Button { Content = "Reset task defaults" });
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
        editor.Children.Add(Stack(10, Columns("*,Auto", Heading("Task routing"), reset), Card(rows, 0)));

        var backups = Stack(10);
        void ShowBackups()
        {
            backups.Children.Clear();
            var order = Backups(routes).ToList();
            order.Add("");
            for (var i = 0; i < order.Count; i++)
            {
                var index = i;
                var label = $"Primary backup {i + 1}";
                backups.Children.Add(Choose(label, Account(label, order[i], value =>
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
        var secondaryBackups = Stack(10);
        void ShowSecondaryBackups()
        {
            secondaryBackups.Children.Clear();
            var order = SecondaryBackups(routes).ToList();
            order.Add("");
            for (var i = 0; i < order.Count; i++)
            {
                var index = i;
                var label = $"Secondary backup {i + 1}";
                secondaryBackups.Children.Add(Choose(label, Account(label, order[i], value =>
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
        editor.Children.Add(Group("Backup accounts · tried in order", backups, secondaryBackups));
        editor.Children.Add(Group("Redirects", Text("Redirects apply to every task assigned to that tier."),
            Choose("Secondary", Pick("Secondary redirect", routes.SecondaryRedirect, ["", "primary", "local"],
                ["No redirect", "Primary", "Local"], v => routes.SecondaryRedirect = v)),
            Choose("Local", Pick("Local redirect", routes.LocalRedirect, ["", "primary", "secondary"],
                ["No redirect", "Primary", "Secondary"], v => routes.LocalRedirect = v))));
    }

    // The open runtime owns tier 3; link to Runtime as the study does instead of offering an account.
    private Control LocalRuntime()
    {
        if (openRuntime == null) return Text("Configured in Runtime", 14, "Body");
        var link = ActionButton(new Button());
        link.HorizontalAlignment = HorizontalAlignment.Stretch;
        link.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        link.Content = Columns("*,Auto", Text("Configured in Runtime", 14, "Body"), Label("Runtime  ↗", "Cyan", 12));
        AutomationProperties.SetName(link, "Configure local runtime");
        link.Click += (_, _) => openRuntime();
        return link;
    }

    private static Border Slot(string number, string name, Control field) =>
        Card(Stack(14, Inline(8, Label(number, "Cyan", 16), Label(name, "Lime", 16)), field), 15);

    // Divided task table row: name, tier and quality share the width as in the study.
    private static Border TaskRow(Control name, Control tier, Control quality, bool divided = true)
    {
        var row = Columns("*,*,14,*", name, tier, new Border(), quality);
        var line = new Border { Padding = new(16, divided ? 6 : 12), Child = row, BorderThickness = new(0, divided ? 1 : 0, 0, 0) };
        line.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Line"));
        return line;
    }

    // A labelled picker row in a group; Pick already set the accessible name.
    private static Grid Choose(string label, ComboBox field)
    {
        field.Width = 260;
        field.HorizontalAlignment = HorizontalAlignment.Right;
        return Columns("*,Auto", Text(label, 16, "Strong"), field);
    }

    private static Grid Spread(params Control[] children)
    {
        var grid = new Grid { ColumnDefinitions = new("*,12,*,12,*") };
        for (var i = 0; i < children.Length; i++) { Grid.SetColumn(children[i], i * 2); grid.Children.Add(children[i]); }
        return grid;
    }
}
