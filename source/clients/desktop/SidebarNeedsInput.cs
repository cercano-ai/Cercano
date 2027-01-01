using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;

namespace Cercano.Desktop;

// Option A (docs/features/desktop/needs-input-comp.html): chats waiting for the user sit in a fixed
// section above the chat list. Membership is the title bar's own attention set, never a second source.
public sealed partial class WorkspaceViewModel
{
    /// <summary>Every waiting chat, whatever the search, folds, paging or archive hide. Oldest arrival first.</summary>
    /// <remarks>Updated in place, so a refresh that changes nothing keeps row focus and scroll.</remarks>
    public ObservableCollection<SidebarEntry> WaitingChats { get; } = [];

    private readonly object waitingGate = new();

    // The app calls this on the UI thread. Without one (a host with no synchronization context),
    // continuations can overlap, and the collection must not be edited twice at once.
    private void SyncWaitingChats()
    {
        lock (waitingGate) UpdateWaitingChats();
    }

    private void UpdateWaitingChats()
    {
        var waiting = history.Where(c => NeedsInput(c.Id)).DistinctBy(c => c.Id).ToDictionary(c => c.Id);
        for (var i = WaitingChats.Count - 1; i >= 0; i--)
        {
            if (!waiting.Remove(WaitingChats[i].Chat!.Id, out var chat)) WaitingChats.RemoveAt(i);
            else if (Entry(chat) is var next && next != WaitingChats[i]) WaitingChats[i] = next;
        }
        foreach (var chat in history)
            if (waiting.Remove(chat.Id)) WaitingChats.Add(Entry(chat));

        SidebarEntry Entry(ChatSummary chat) =>
            new(string.IsNullOrWhiteSpace(chat.Title) ? "Untitled chat" : chat.Title, chat, state.Pins.Contains(chat.Id), this)
            {
                WaitingDetail = $"{ProjectLabel(chat)} · {InputKindLabel(inputKinds.GetValueOrDefault(chat.Id))}",
                ListedAsSelected = selected?.Id == chat.Id
            };
    }

    private string ProjectLabel(ChatSummary chat)
    {
        if (NamedProjects)
            return projectState.ProjectOf(chat.Id) is not { } id ? "Unfiled"
                : projectState.Projects.FirstOrDefault(p => p.Id == id)?.Name is { } name && !string.IsNullOrWhiteSpace(name)
                    ? name : "Untitled project";
        if (chat.Project.Length == 0) return "No project";
        return Path.GetFileName(chat.Project.TrimEnd('/', '\\')) is { Length: > 0 } folder ? folder : chat.Project;
    }

    private const string PausedKind = "paused"; // local: a recorded blocker, not a wire request kind

    // Most specific first; a chat waiting on several requests names the first of these.
    private static readonly string[] InputKinds = ["permission", "authentication", "prose", PausedKind];

    private static int InputKindRank(string kind) => Array.IndexOf(InputKinds, kind) is >= 0 and var rank ? rank : InputKinds.Length;

    private static string InputKindLabel(string? kind) => kind switch
    {
        "permission" => "Approval",
        "authentication" => "Sign-in",
        "prose" => "Question",
        PausedKind => "Paused",
        _ => "Needs input" // a kind this client does not know
    };
}

/// <summary>The waiting section above the chat list. The section takes only what it needs, up to half
/// of the height, then scrolls; the chat list always keeps the rest.</summary>
public sealed class SidebarListsPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        var (section, list) = (Children[0], Children[1]);
        section.Measure(availableSize.WithHeight(availableSize.Height / 2));
        list.Measure(availableSize.WithHeight(Math.Max(0, availableSize.Height - section.DesiredSize.Height)));
        return new(Math.Max(section.DesiredSize.Width, list.DesiredSize.Width), section.DesiredSize.Height + list.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var top = Math.Min(Children[0].DesiredSize.Height, finalSize.Height);
        Children[0].Arrange(new(0, 0, finalSize.Width, top));
        Children[1].Arrange(new(0, top, finalSize.Width, finalSize.Height - top));
        return finalSize;
    }
}
