using Grpc.Core;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Cercano.Desktop;

public sealed record ChatSummary(string Id, string Title, string Project, string Recap);

public sealed class WorkspaceViewModel : INotifyPropertyChanged
{
    private readonly Dictionary<string, string> drafts = new();
    private ChatSummary? selected;
    private string query = "";
    private IReadOnlyList<ChatSummary> history = [];
    public event PropertyChangedEventHandler? PropertyChanged;
    private string status = "Not connected";
    public string Status
    {
        get => status;
        private set { status = value; Changed(); }
    }

    public async Task LoadAsync(IAgentSession session, string address, CancellationToken token)
    {
        Status = $"Connecting to {address}…";
        var chats = await session.ListAsync(token);
        if (token.IsCancellationRequested) return;
        history = chats;
        Changed(nameof(Chats));
        Status = $"{address}  ·  {history.Count} chats";
    }

    internal void ConnectionFailed(Exception error) => Status = error switch
    {
        ArgumentException => "Use --address host:port.",
        RpcException { StatusCode: StatusCode.Unimplemented } => "Agent does not support this operation.",
        RpcException { StatusCode: StatusCode.PermissionDenied or StatusCode.Unauthenticated } => "Agent denied access.",
        InvalidOperationException => "Cannot connect. Check development host and credential settings.",
        _ => "Agent connection failed. Check the address and agent status."
    };
    public string Title => Selected?.Title ?? "New chat";
    public string Draft
    {
        get => drafts.GetValueOrDefault(Selected?.Id ?? "", "");
        set => drafts[Selected?.Id ?? ""] = value ?? "";
    }
    public ChatSummary? Selected
    {
        get => selected;
        set
        {
            if (selected == value) return;
            selected = value;
            Changed();
            Changed(nameof(Title));
            Changed(nameof(Draft));
        }
    }
    public string Query
    {
        get => query;
        set { query = value ?? ""; Changed(nameof(Chats)); }
    }
    public IEnumerable<ChatSummary> Chats => history.Where(c =>
        c.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        c.Project.Contains(query, StringComparison.OrdinalIgnoreCase));
    public void NewChat() => Selected = null;
    private void Changed([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
