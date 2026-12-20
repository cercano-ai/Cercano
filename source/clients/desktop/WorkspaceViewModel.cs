using System.Collections.ObjectModel;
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
    public string Status => "Not connected";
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
