using System.ComponentModel;
using System.Text.RegularExpressions;

namespace Cercano.Desktop;

internal enum ApprovalLinkOutcome { Ignored, Opened, Unavailable }

/// Validates plan/spec paths shown in an approval review and finds the root the server resolves them against.
internal static class ApprovalReviewLinks
{
    private const string DefaultSuffix = " (default)";

    // Literal repo-relative Markdown paths only: no anchors, line suffixes, schemes, spaces or dot components.
    private static readonly Regex SafePath = new(
        @"\A(?:[A-Za-z0-9_][A-Za-z0-9._-]*/)*[A-Za-z0-9_][A-Za-z0-9._-]*\.(?:md|markdown)\z",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    /// Returns the previewable repo-relative path for a review "Spec path"/"Plan path" value, or null.
    internal static string? PreviewPath(string? shown)
    {
        if (string.IsNullOrEmpty(shown) || shown.Length > 1024) return null;
        var path = shown.EndsWith(DefaultSuffix, StringComparison.Ordinal) ? shown[..^DefaultSuffix.Length] : shown;
        while (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        if (!SafePath.IsMatch(path)) return null;
        return path.Split('/').Any(p => p is "." or "..") ? null : path;
    }

    /// The server resolves planning docs from the git worktree root of the chat's work directory
    /// (request_plan_approval → gitflow AtWorktreeRoot), or the work directory itself outside Git.
    /// Never falls back to the process directory.
    internal static string? ResolveRoot(string devWorkDir)
    {
        var (folder, explicitFolder) = AgentSession.ResolveFolder(devWorkDir);
        if (!explicitFolder) return null;
        try
        {
            for (var dir = new DirectoryInfo(folder); dir != null; dir = dir.Parent)
            {
                if (dir.Parent == null) break; // A filesystem root isn't a workspace.
                var git = Path.Combine(dir.FullName, ".git");
                if (Directory.Exists(git) || File.Exists(git)) return Path.TrimEndingDirectorySeparator(dir.FullName);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            System.Security.SecurityException)
        {
            return null;
        }
        return folder;
    }
}

public sealed partial class WorkspaceViewModel
{
    /// Opens a plan/spec document from the displayed approval review in the embedded preview.
    /// Never answers, dismisses or launches anything externally.
    internal async Task<ApprovalLinkOutcome> OpenApprovalDocumentAsync(ToolPrompt prompt, string shownPath)
    {
        if (Selected is not { } chat || ChangingChat || !MainVisible || !Transcript.Previewable ||
            !ReferenceEquals(CurrentPrompt, prompt) || lifetime.IsCancellationRequested)
            return ApprovalLinkOutcome.Ignored;
        if (ApprovalReviewLinks.PreviewPath(shownPath) is not { } path) return ApprovalLinkOutcome.Unavailable;

        CancelMarkdownLinkRequest();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        markdownLinkRequest = request;
        var rows = Transcript;
        var folder = rows.DevWorkDir;
        bool IsCurrent() => markdownLinkRequest == request && !request.IsCancellationRequested &&
            Selected?.Id == chat.Id && !ChangingChat && MainVisible && ReferenceEquals(rows, Transcript) &&
            rows.DevWorkDir == folder && ReferenceEquals(CurrentPrompt, prompt);
        void OnWorkspaceChanged(object? sender, PropertyChangedEventArgs change)
        {
            if (!IsCurrent()) request.Cancel();
        }

        PropertyChanged += OnWorkspaceChanged;
        try
        {
            var root = await Task.Run(() => ApprovalReviewLinks.ResolveRoot(folder), request.Token);
            if (!IsCurrent()) return ApprovalLinkOutcome.Ignored;
            if (root == null) return ApprovalLinkOutcome.Unavailable;
            var document = await MarkdownDocumentReader(root, path, request.Token);
            if (!IsCurrent()) return ApprovalLinkOutcome.Ignored;
            if (document == null || !document.IsMarkdown) return ApprovalLinkOutcome.Unavailable;
            ShowDocument(chat, root, document);
            return ApprovalLinkOutcome.Opened;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            return ApprovalLinkOutcome.Ignored;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or InvalidOperationException or Win32Exception or System.Security.SecurityException)
        {
            return IsCurrent() ? ApprovalLinkOutcome.Unavailable : ApprovalLinkOutcome.Ignored;
        }
        finally
        {
            PropertyChanged -= OnWorkspaceChanged;
            if (markdownLinkRequest == request) markdownLinkRequest = null;
        }
    }
}
