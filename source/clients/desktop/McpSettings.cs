using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Grpc.Core;
using static Cercano.Desktop.SettingsUi;

namespace Cercano.Desktop;

internal sealed class McpSettings : UserControl, ISettingsPage
{
    private readonly WorkspaceViewModel workspace;
    private long revision;
    private readonly StackPanel servers = new() { Spacing = 14 };
    private readonly TextBlock status = Text("");
    private readonly Button refresh = new() { Content = "Refresh" };
    private readonly TextBox name = new() { PlaceholderText = "Server name", MaxLength = 60 };
    private readonly TextBox command = new() { PlaceholderText = "Executable on the agent" };
    private readonly TextBox arguments = new() { PlaceholderText = "Arguments, one per line", AcceptsReturn = true, MinHeight = 80 };
    private readonly Button review = new() { Content = "Review server" };
    private readonly Button confirm = new() { Content = "Save and start", IsVisible = false };
    private readonly Button cancel = new() { Content = "Cancel", IsVisible = false };
    private readonly Button add = new() { Content = AddLabel };
    private readonly StackPanel form = new() { Spacing = 12 };
    private readonly Border formCard;
    private readonly StackPanel notice;

    public McpSettings(WorkspaceViewModel workspace)
    {
        this.workspace = workspace;
        form.Children.Add(Heading("New server · stdio"));
        form.Children.Add(name);
        form.Children.Add(command);
        form.Children.Add(arguments);
        form.Children.Add(ActionButton(review, ActionKind.Primary));
        AutomationProperties.SetName(name, "Server name");
        AutomationProperties.SetName(command, "Executable on the agent");
        AutomationProperties.SetName(arguments, "Arguments, one per line");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        formCard = Card(form);
        formCard.IsVisible = false;
        var decision = Flow(ActionButton(confirm, ActionKind.Primary), ActionButton(cancel));
        decision.Bind(IsVisibleProperty, confirm.GetObservable(IsVisibleProperty)); // No gap while idle.
        notice = Stack(12, status, decision);
        add.Click += (_, _) =>
        {
            ShowForm(!formCard.IsVisible);
            if (formCard.IsVisible) name.Focus();
        };
        Content = Page("MCP", "Manage connections to Model Context Protocol servers.",
            Columns("*,Auto", Heading("Servers"), Inline(8, ActionButton(refresh), ActionButton(add, ActionKind.Primary))),
            formCard, notice, servers);
    }

    private void ShowForm(bool visible)
    {
        formCard.IsVisible = visible;
        add.Content = visible ? "Hide form" : AddLabel;
    }

    // The confirmation sits above the server list, which can be longer than the window.
    private void ShowConfirmation()
    {
        confirm.IsVisible = cancel.IsVisible = true;
        Dispatcher.UIThread.Post(() => notice.BringIntoView(), DispatcherPriority.Background);
    }

    private static Control ServerCard(McpEntry entry, Action<McpEntry, McpAction> review)
    {
        var (state, ink) = entry.Enabled == false ? ("○ Disabled", "Muted") : entry.State switch
        {
            "ready" => ("● Ready", "Lime"),
            "warming" => ("● Warming", "Warning"),
            "failed" => ("● Failed", "Error"),
            _ => ("○ Unknown", "Muted")
        };
        var detail = $"{entry.ToolCount} {(entry.ToolCount == 1 ? "tool" : "tools")}";
        if (entry.Transport.Length != 0) detail = $"{entry.Transport}  ·  {detail}";
        var controls = Inline(8, Label(state, ink));
        if (string.IsNullOrWhiteSpace(entry.RegistrationId)) detail += "  ·  Update the agent to enable Restart and Remove.";
        else
        {
            if (entry.Enabled is { } enabled)
            {
                var toggle = new ToggleSwitch { IsChecked = enabled, OnContent = "", OffContent = "" };
                AutomationProperties.SetName(toggle, $"Enable {entry.Name}");
                toggle.IsCheckedChanged += (_, _) =>
                {
                    if (toggle.IsChecked == enabled) return;
                    toggle.IsChecked = enabled; // Shows the saved setting until the agent confirms a change.
                    review(entry, enabled ? McpAction.Disable : McpAction.Enable);
                };
                controls.Children.Add(toggle);
            }
            foreach (var action in new[] { McpAction.Restart, McpAction.Remove })
            {
                if (action == McpAction.Restart && entry.Enabled == false) continue;
                var button = ActionButton(new Button { Content = action.ToString(), Command = new ActionCommand(() => review(entry, action)) },
                    action == McpAction.Remove ? ActionKind.Danger : ActionKind.Secondary);
                AutomationProperties.SetName(button, $"{action} {entry.Name}");
                controls.Children.Add(button);
            }
        }
        return Card(Row(entry.Name, detail, controls));
    }

    public async Task RefreshAsync(CancellationToken token)
    {
        var current = ++revision;
        confirm.Command = null;
        confirm.As(ActionKind.Primary).Content = "Save and start";
        servers.IsEnabled = true;
        var scope = workspace.CaptureGeneralScope();
        servers.Children.Clear();
        status.Text = "Loading servers…";
        form.IsEnabled = add.IsEnabled = refresh.IsEnabled = confirm.IsVisible = cancel.IsVisible = false;
        if (scope.Viewing || scope.Session is not IMcpSession session)
        {
            status.Text = "Connect to an agent to manage servers.";
            return;
        }
        bool Current() => current == revision && !token.IsCancellationRequested && !scope.Lifetime.IsCancellationRequested &&
            scope.Matches(workspace.CaptureGeneralScope());
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, scope.Lifetime);
        IReadOnlyList<McpEntry> entries;
        try { entries = await session.ListServersAsync(linked.Token); }
        catch (Exception e) when (e is RpcException or IOException or OperationCanceledException or InvalidOperationException)
        {
            if (Current()) status.Text = "Could not load servers. Reopen this page to try again.";
            return;
        }
        if (!Current()) return;
        foreach (var entry in entries) servers.Children.Add(ServerCard(entry, Review));
        if (entries.Count == 0) servers.Children.Add(Card(Text("No servers listed.")));
        status.Text = $"Agent: {session.Address}. Commands and arguments are saved as plain text. Do not enter secrets.";
        form.IsEnabled = add.IsEnabled = refresh.IsEnabled = true;
        refresh.Command = new ActionCommand(() => { if (Current()) _ = RefreshAsync(token); });
        cancel.Command = new ActionCommand(() => { if (Current()) _ = RefreshAsync(token); });
        review.Command = new ActionCommand(() =>
        {
            if (!Current() || !form.IsEnabled) return;
            var request = new Agent.AddMcpServerRequest { Name = name.Text?.Trim() ?? "", Command = command.Text?.Trim() ?? "" };
            if (request.Name.Length == 0 || request.Command.Length == 0 || request.Name.Any(char.IsControl) || request.Command.Any(char.IsControl))
            {
                status.Text = "Enter a server name and executable.";
                return;
            }
            if (entries.Any(s => s.Name == request.Name)) { status.Text = Duplicate; return; }
            request.Args.Add((arguments.Text ?? "").ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries));
            servers.IsEnabled = form.IsEnabled = add.IsEnabled = refresh.IsEnabled = false;
            ShowConfirmation();
            status.Text = $"Run the command above on {session.Address}? The agent saves it and its arguments in plain text and starts it now and on future launches. Only run commands you trust.";
            confirm.Command = new ActionCommand(() => { if (Current() && confirm.IsVisible) _ = Execute(ct => session.CreateServerAsync(request, ct)); });
        });

        void Review(McpEntry entry, McpAction action)
        {
            if (!Current() || !servers.IsEnabled) return;
            servers.IsEnabled = form.IsEnabled = add.IsEnabled = refresh.IsEnabled = false;
            ShowConfirmation();
            confirm.As(action == McpAction.Remove ? ActionKind.Danger : ActionKind.Primary).Content = $"Confirm {action}";
            status.Text = $"{action} {entry.Name} on {session.Address}? " + action switch
            {
                McpAction.Remove => "This stops the server and deletes its saved settings for all clients.",
                McpAction.Enable => "The agent runs the saved command now and on future launches. Only enable servers you trust.",
                McpAction.Disable => "This stops the server for all clients and keeps its saved settings.",
                _ => "This interrupts current use and runs the saved command again on the agent."
            };
            confirm.Command = new ActionCommand(() =>
            {
                if (Current() && confirm.IsVisible) _ = Execute(ct => session.ChangeServerAsync(entry, action, ct), action);
            });
        }

        async Task Execute(Func<CancellationToken, Task<McpOutcome>> change, McpAction? action = null)
        {
            confirm.IsVisible = cancel.IsVisible = false;
            status.Text = "Updating servers…";
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, scope.Lifetime);
            McpOutcome outcome;
            try { outcome = await change(operation.Token); }
            catch (Exception e) when (e is RpcException or IOException or OperationCanceledException or InvalidOperationException)
            { outcome = McpOutcome.Unknown; }
            if (!Current()) return;
            if (outcome == McpOutcome.Created)
            {
                name.Text = command.Text = arguments.Text = "";
                ShowForm(false);
            }
            await RefreshAsync(token);
            if (token.IsCancellationRequested || revision != current + 1 || !scope.Matches(workspace.CaptureGeneralScope())) return;
            status.Text = (outcome switch {
                McpOutcome.Changed => action switch
                {
                    McpAction.Remove => "Server removed.",
                    McpAction.Enable => "Server enabled. Check its connection state.",
                    McpAction.Disable => "Server disabled.",
                    _ => "Server restarted. Check its connection state."
                },
                McpOutcome.Created => "Server added. Check its connection state.",
                McpOutcome.Duplicate => Duplicate,
                McpOutcome.Unsupported when action != null => "Update the agent to change this server.",
                McpOutcome.Unsupported => "Update the agent to add servers without replacing existing ones.",
                _ => $"{action?.ToString() ?? "Add"} not confirmed. Review the current server before trying again."
            }) + (refresh.IsEnabled ? "" : " Could not refresh the server list.");
        }
    }

    private const string AddLabel = "+ Add server";
    private const string Duplicate = "That name is in use. Choose another name.";
    private sealed class ActionCommand(Action action) : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => action();
    }
}
