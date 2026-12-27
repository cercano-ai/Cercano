namespace Cercano.Desktop;

/// <summary>What the fixed sidebar recap pane shows: the previewed (hovered or
/// keyboard-focused) chat, otherwise the selected chat.</summary>
public sealed record SidebarRecapView(string Title, string Text, bool HasRecap);

public sealed partial class WorkspaceViewModel
{
    private string? hoveredChat;
    private string? focusedChat;

    public SidebarRecapView SidebarRecap
    {
        get
        {
            var chat = Preview(hoveredChat) ?? Preview(focusedChat) ?? selected;
            if (chat == null) return new("No chat selected", "Hover or select a chat to see its recap.", false);
            var title = string.IsNullOrWhiteSpace(chat.Title) ? "Untitled chat" : chat.Title;
            return DisplayRecap(chat) is { } recap ? new(title, recap, true) : new(title, "No recap yet.", false);

            ChatSummary? Preview(string? id) => id == null ? null : history.FirstOrDefault(c => c.Id == id);
        }
    }

    /// <summary>Preview only: never selects, navigates or rebuilds the sidebar list.</summary>
    internal void HoverSidebarChat(ChatSummary? chat) => SetPreview(ref hoveredChat, chat?.Id);

    internal void FocusSidebarChat(ChatSummary? chat) => SetPreview(ref focusedChat, chat?.Id);

    internal void EndSidebarHover(ChatSummary chat) { if (hoveredChat == chat.Id) HoverSidebarChat(null); }

    internal void EndSidebarFocus(ChatSummary chat) { if (focusedChat == chat.Id) FocusSidebarChat(null); }

    private void SetPreview(ref string? field, string? id)
    {
        if (field == id) return;
        field = id;
        Changed(nameof(SidebarRecap));
    }
}
