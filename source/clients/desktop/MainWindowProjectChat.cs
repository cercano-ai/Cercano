using Avalonia.Controls;

namespace Cercano.Desktop;

// Phase 3 item 3: "New chat in project…" from a project header's menu. The starting folder is
// prefilled from the project's default directory, or for a project without one from the folder an
// ordinary New chat starts in (when that is a safe existing folder), and can be overridden; a blank or relative
// path keeps Create disabled (no silent fallback). An unconfirmed attempt keeps the dialog open
// with its folder locked so the retry resends the same request instead of creating another chat.
public partial class MainWindow
{
    private MenuItem NewProjectChatMenuItem(ProjectInfo project, WorkspaceViewModel model) =>
        MenuAction("New chat in project…", () => NewProjectChatAsync(project, model));

    private Task NewProjectChatAsync(ProjectInfo project, WorkspaceViewModel model)
    {
        var pending = model.PendingProjectChatFolder(project.Id);
        // No project default: offer the folder an ordinary New chat would start in (visible, editable).
        var ordinary = project.DefaultDir.Length == 0 ? model.OrdinaryNewChatFolder : "";
        var dir = AutomationName(new TextBox
        {
            Text = pending ?? (project.DefaultDir.Length != 0 ? project.DefaultDir : ordinary),
            PlaceholderText = "Full path to the starting folder",
            IsReadOnly = pending != null,
        }, "Starting folder");
        var note = Caption(ProjectChatFolderNote(project, pending != null, ordinary.Length != 0));
        return ProjectDialogAsync(model, "New chat in project", "Create chat", ActionKind.Primary,
            [Caption($"Start a new chat in “{project.Name}”. Starting folder (full path):"), dir, note],
            dir,
            () => ValidProjectChatFolder(dir.Text),
            async () =>
            {
                var made = await model.NewChatInProjectAsync(project.Id, dir.Text);
                // Only the same folder may be resent after an unconfirmed answer.
                var locked = model.PendingProjectChatFolder(project.Id) != null;
                dir.IsReadOnly = locked;
                note.Text = ProjectChatFolderNote(project, locked, ordinary.Length != 0);
                return made.Outcome;
            });
    }

    internal static bool ValidProjectChatFolder(string? text) =>
        !string.IsNullOrWhiteSpace(text) && Path.IsPathFullyQualified(text.Trim());

    internal const string ProjectChatOrdinaryFolderNote =
        "This project has no default directory. Prefilled with the folder a new chat normally starts in; change it to start somewhere else.";

    private static string ProjectChatFolderNote(ProjectInfo project, bool retrying, bool ordinary) =>
        retrying ? "The last attempt was not confirmed. Try again to resend it with the same folder; no second chat is created."
        : project.DefaultDir.Length != 0 ? "Prefilled with the project's default directory. Change it to start somewhere else; the default is not changed."
        : ordinary ? ProjectChatOrdinaryFolderNote
        : "This project has no default directory. Enter the folder this chat should start in.";
}
