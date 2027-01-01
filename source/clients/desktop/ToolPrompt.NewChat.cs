using System.Globalization;
using System.Text;

namespace Cercano.Desktop;

/// <summary>One validated new-chat destination, exactly as disclosed next to its button.</summary>
public sealed record NewChatOffer(string Title, string Destination, string Folder, string Documents, string? Caution)
{
    internal Agent.ExecuteInNewChatOffer Wire { get; private init; } = new();

    /// Null unless this connection owns the chat, so the user can reconnect and answer the new one, and every
    /// fact the user must see is present and can be shown faithfully.
    internal static NewChatOffer? From(Agent.PermissionRequired request, bool pinned)
    {
        if (!pinned || request.ToolName != "request_autonomous_execution" || !request.SupportsExactDecision || request.BackgroundTurn ||
            request.NewChatOffer is not { } offer ||
            !Showable(offer.Title) || !Showable(offer.WorkDir) || !Showable(offer.PlanPath) || !Showable(offer.SpecPath) ||
            !Path.IsPathFullyQualified(offer.WorkDir)) return null;
        string destination;
        string? caution = null;
        switch (offer.Destination)
        {
            case Agent.NewChatDestinationKind.ManagedWorktree:
                if (!Showable(offer.Branch) || !ToolPrompt.IsCommit(offer.Commit)) return null;
                destination = $"Creates a Git worktree at commit {offer.Commit}, on new branch {offer.Branch}.";
                if (offer.SourceHasUncommittedChanges)
                    caution = "The current folder has uncommitted changes. The new chat will not see them.";
                break;
            case Agent.NewChatDestinationKind.SharedFolder:
                if (offer.Branch.Length != 0 || offer.Commit.Length != 0) return null;
                destination = "This project is not in Git. The new chat shares this chat's folder, so both can change the same files.";
                break;
            default:
                return null; // Unspecified, or a kind this client cannot explain.
        }
        return new(offer.Title, destination, offer.WorkDir, $"{offer.SpecPath}, {offer.PlanPath}", caution) { Wire = offer.Clone() };
    }

    internal static bool Showable(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 4096 &&
        !value.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);
}

public sealed partial class ToolPrompt
{
    private Func<ToolPrompt, Task>? executeInNewChat;
    public NewChatOffer? NewChat { get; private set; }
    public bool HasNewChat => NewChat != null;

    // Set before the prompt is shown; a displayed prompt never changes.
    internal void OfferNewChat(NewChatOffer offer, Func<ToolPrompt, Task> execute) => (NewChat, executeInNewChat) = (offer, execute);

    /// Which helper asks, when it is not the chat itself.
    public string? Asker { get; internal set; }

    // The task text is written by a model, so it is shown only when it cannot disguise anything.
    internal static string DescribeHelper(string source) => "Asked by a helper working for this chat." +
        (NewChatOffer.Showable(source) ? " " + (source.Length > 300 ? source[..300] + "…" : source) : "");

    public Task ExecuteInNewChat() => executeInNewChat?.Invoke(this) ?? Task.CompletedTask;

    internal static bool IsCommit(string value) => Matches(value, @"\A(?:[0-9a-f]{40}|[0-9a-f]{64})\z");
}
