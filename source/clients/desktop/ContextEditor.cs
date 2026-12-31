using Avalonia.Controls;
using Avalonia.Media;
using Grpc.Core;

namespace Cercano.Desktop;

public interface IContextReview
{
    Task<IReadOnlyList<Agent.ContextTurn>> ReviewTurnsAsync(string chat, CancellationToken token);
}

public sealed partial class AgentSession : IContextReview
{
    public async Task<IReadOnlyList<Agent.ContextTurn>> ReviewTurnsAsync(string chat, CancellationToken token)
    {
        if (viewer || pin != null && pin.Conversation != chat) throw new InvalidOperationException();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        return (await client.GetConversationTurnsAsync(new() { ConversationId = chat },
            deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: request.Token)).Turns;
    }
}

public sealed partial class WorkspaceViewModel
{
    internal Action? OpenContextSettings { get; set; }
    internal bool CanEditContext => !Viewing && MainVisible && !ChangingChat && reading == null &&
        Selected is { } chat && Owns(chat.Id) && !active.ContainsKey(chat.Id) && !interrupted.Contains(chat.Id);

    // After dispatch, even an interrupted write may have changed shared history.
    internal async Task<string> RemoveReviewedAsync(IContextEditSession service, string chat, string[] ids)
    {
        if (!CanEditContext || Selected?.Id != chat || agent != service || lifetime.IsCancellationRequested)
            return "Chat changed. Nothing sent.";
        interrupted.Add(chat);
        UpdateActions();
        int? count = null;
        try { count = await service.RemoveTurnsAsync(chat, ids, lifetime); }
        catch (Exception e) when (ContextEditor.Expected(e)) { }
        if (agent != service || Selected?.Id != chat || lifetime.IsCancellationRequested)
            return "Check saved messages before continuing.";
        if (reading == null) await CheckHistory();
        if (count != ids.Length || interrupted.Contains(chat) || Selected?.Id != chat || ids.Any(id => Transcript.Find(id) != null))
            return "Removal not confirmed. Check saved messages. Nothing was retried.";
        return $"Removed {count} saved turn(s).";
    }
}

internal sealed class ContextEditor : StackPanel
{
    private readonly WorkspaceViewModel workspace;
    private readonly TextBox instruction = new() { PlaceholderText = "Describe the messages to remove" };
    private readonly Button propose = new() { Content = "Propose removal" };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel review = new() { Spacing = 8 };
    private int version;
    private CancellationToken page;

    internal ContextEditor(WorkspaceViewModel workspace)
    {
        this.workspace = workspace;
        Spacing = 10;
        Children.Add(SettingsUi.Heading("Edit saved messages"));
        Children.Add(SettingsUi.Card(SettingsUi.Stack(12,
            SettingsUi.Text("The agent uses a model to review message summaries. Review the proposed changes before deleting anything."),
            instruction, SettingsUi.ActionButton(propose), SettingsUi.Ink(status, "Body"), review)));
        Avalonia.Automation.AutomationProperties.SetName(instruction, "Messages to remove");
        Avalonia.Automation.AutomationProperties.SetLiveSetting(status, Avalonia.Automation.AutomationLiveSetting.Polite);
        propose.Click += async (_, _) => await Propose();
    }

    internal void Reset(CancellationToken token)
    {
        version++;
        page = token;
        review.Children.Clear();
        status.Text = instruction.Text = "";
        instruction.IsEnabled = propose.IsEnabled = true;
        IsVisible = !token.IsCancellationRequested && workspace.CanEditContext &&
            workspace.CaptureUsageScope(true).Session is IContextEditSession and IContextReview;
    }

    internal static bool Expected(Exception e) => e is IOException or InvalidOperationException or
        RpcException or OperationCanceledException or ArgumentException or InvalidDataException;

    private async Task Propose()
    {
        var scope = workspace.CaptureUsageScope(true);
        var rows = workspace.Transcript;
        if (scope.Session is not IContextEditSession service || service is not IContextReview reader ||
            scope.Chat is not { } chat || string.IsNullOrWhiteSpace(instruction.Text) || !propose.IsEnabled) return;
        int attempt = ++version;
        bool Current() => attempt == version && !page.IsCancellationRequested && !scope.Lifetime.IsCancellationRequested &&
            scope.Matches(workspace.CaptureUsageScope(true)) && rows == workspace.Transcript && workspace.CanEditContext;
        if (!Current()) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(page, scope.Lifetime);
        instruction.IsEnabled = propose.IsEnabled = false;
        status.Text = "Preparing proposal…";
        try
        {
            var proposal = await service.ProposeAsync(chat.Id, instruction.Text, linked.Token);
            if (!Current()) return;
            var ids = proposal.DeleteIds.ToArray();
            if (ids.Length == 0) { status.Text = "Nothing to remove."; return; }
            var targets = ids.ToHashSet(StringComparer.Ordinal);
            if (targets.Count != ids.Length || ids.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException();
            var saved = await reader.ReviewTurnsAsync(chat.Id, linked.Token);
            if (!Current()) return;
            var previews = new List<string>();
            foreach (var turn in saved)
            {
                if (!targets.Remove(turn.Id)) continue;
                var text = turn.Kind is "tool_use" or "tool_result" ? turn.Kind : turn.Body;
                previews.Add($"{turn.Role} · {turn.Id}\n{text}{(turn.Truncated ? " … [shortened]" : "")}");
            }
            if (targets.Count != 0) throw new InvalidDataException();
            status.Text = $"Proposal: {proposal.Rationale}";
            review.Children.Add(new ListBox { ItemsSource = previews, MaxHeight = 220 });
            review.Children.Add(SettingsUi.Text($"Permanently remove {ids.Length} saved turn(s) from {chat.Title} for all clients? This cannot be undone.", ink: "Warning"));
            var no = new Button { Content = "Keep everything" };
            var yes = new Button { Content = "Remove permanently" };
            review.Children.Add(SettingsUi.Flow(SettingsUi.ActionButton(no), SettingsUi.ActionButton(yes, ActionKind.Danger)));
            no.Click += (_, _) => { if (Current()) Reset(page); };
            yes.Click += async (_, _) =>
            {
                if (!Current()) return;
                var write = ++version;
                review.Children.Clear();
                status.Text = "Checking removal…";
                var result = await workspace.RemoveReviewedAsync(service, chat.Id, ids);
                if (version != write || page.IsCancellationRequested) return;
                status.Text = result;
                instruction.Text = "";
                instruction.IsEnabled = propose.IsEnabled = workspace.CanEditContext;
            };
        }
        catch (Exception e) when (Expected(e))
        {
            if (Current()) status.Text = "Could not verify the proposal. Nothing removed.";
        }
        finally
        {
            if (version == attempt && review.Children.Count == 0) instruction.IsEnabled = propose.IsEnabled = true;
        }
    }
}
