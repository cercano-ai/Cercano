using Avalonia.Controls;
using Avalonia.Media;
using Grpc.Core;

namespace Cercano.Desktop;

internal sealed class McpSettings : UserControl, ISettingsPage
{
    private readonly WorkspaceViewModel workspace;
    private long revision;
    private readonly StackPanel servers = new() { Spacing = 10 };
    private readonly TextBlock status = Label("");
    private readonly Button refresh = new() { Content = "Refresh" };
    private readonly TextBox name = new() { PlaceholderText = "Server name", MaxLength = 60 };
    private readonly TextBox command = new() { PlaceholderText = "Executable on the agent" };
    private readonly TextBox arguments = new() { PlaceholderText = "Arguments, one per line", AcceptsReturn = true, MinHeight = 80 };
    private readonly Button review = new() { Content = "Review server" };
    private readonly Button confirm = new() { Content = "Save and start", IsVisible = false };
    private readonly Button cancel = new() { Content = "Cancel", IsVisible = false };
    private readonly StackPanel form = new() { Spacing = 10 };
    private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    public McpSettings(WorkspaceViewModel workspace)
    {
        this.workspace = workspace;
        form.Children.Add(Label("New server · stdio"));
        form.Children.Add(name);
        form.Children.Add(command);
        form.Children.Add(arguments);
        form.Children.Add(review);
        Content = new StackPanel { Spacing = 14, Children = {
            new TextBlock { Text = "Tool servers", FontSize = 22 }, servers, refresh, form, status,
            new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 10, Children = { confirm, cancel } }
        } };
    }

    public async Task RefreshAsync(CancellationToken token)
    {
        var current = ++revision;
        confirm.Command = null;
        var scope = workspace.CaptureGeneralScope();
        servers.Children.Clear();
        status.Text = "Loading servers…";
        form.IsEnabled = refresh.IsEnabled = confirm.IsVisible = cancel.IsVisible = false;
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
        foreach (var entry in entries)
            servers.Children.Add(Label($"{entry.Name}  ·  {entry.State}  ·  {entry.ToolCount} tools"));
        if (entries.Count == 0) servers.Children.Add(Label("No servers listed."));
        status.Text = $"Agent: {session.Address}. Commands and arguments are saved as plain text. Do not enter secrets.";
        form.IsEnabled = refresh.IsEnabled = true;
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
            form.IsEnabled = refresh.IsEnabled = false;
            confirm.IsVisible = cancel.IsVisible = true;
            status.Text = $"Run the command above on {session.Address}? The agent saves it and its arguments in plain text and starts it now and on future launches. Only run commands you trust.";
            confirm.Command = new ActionCommand(() => { if (Current() && confirm.IsVisible) _ = Create(request); });
        });

        async Task Create(Agent.AddMcpServerRequest request)
        {
            confirm.IsVisible = cancel.IsVisible = false;
            status.Text = "Adding server…";
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, scope.Lifetime);
            McpOutcome outcome;
            try { outcome = await session.CreateServerAsync(request, operation.Token); }
            catch (Exception e) when (e is RpcException or IOException or OperationCanceledException or InvalidOperationException)
            { outcome = McpOutcome.Unknown; }
            if (!Current()) return;
            if (outcome == McpOutcome.Created) name.Text = command.Text = arguments.Text = "";
            await RefreshAsync(token);
            if (token.IsCancellationRequested || revision != current + 1 || !scope.Matches(workspace.CaptureGeneralScope())) return;
            status.Text = (outcome switch {
                McpOutcome.Created => "Server added. Check its connection state.",
                McpOutcome.Duplicate => Duplicate,
                McpOutcome.Unsupported => "Update the agent to add servers without replacing existing ones.",
                _ => "Add not confirmed. Check the agent before trying again."
            }) + (refresh.IsEnabled ? "" : " Could not refresh the server list.");
        }
    }

    private const string Duplicate = "That name is in use. Choose another name.";
    private sealed class ActionCommand(Action action) : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => action();
    }
}
