using System.ComponentModel;
using System.Diagnostics;

namespace Cercano.Desktop;

public sealed partial class WorkspaceViewModel
{
    internal Func<Uri, Task> MarkdownLinkOpener { get; set; } = OpenInDefaultBrowser;
    internal Func<string, string, CancellationToken, Task<WorkspaceDocument?>> MarkdownDocumentReader { get; set; }
        = WorkspaceDocument.ReadAsync;

    private CancellationTokenSource? markdownLinkRequest;

    /// Routes a clicked Markdown link belonging to the displayed chat transcript.
    public async Task OpenMarkdownLinkAsync(TranscriptRow row, string target)
    {
        if (Selected is not { } chat || ChangingChat || !MainVisible || !Transcript.Previewable ||
            !ReferenceEquals(Transcript.Find(row.Id), row) || lifetime.IsCancellationRequested) return;

        CancelMarkdownLinkRequest();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        markdownLinkRequest = request;
        var rows = Transcript;
        var folder = rows.DevWorkDir;
        bool IsCurrent() => markdownLinkRequest == request && !request.IsCancellationRequested &&
            Selected?.Id == chat.Id && !ChangingChat && MainVisible && ReferenceEquals(rows, Transcript) &&
            rows.DevWorkDir == folder && ReferenceEquals(rows.Find(row.Id), row);
        void OnWorkspaceChanged(object? sender, PropertyChangedEventArgs change)
        {
            if (!IsCurrent()) request.Cancel();
        }

        PropertyChanged += OnWorkspaceChanged;
        try
        {
            if (TryGetHttpsLink(target) is { } url)
            {
                // Opt-in beta only: a deliberately activated link of the displayed chat's current
                // row opens in the local browser pane. Otherwise the system browser, as before.
                if (BrowserBeta && browsers != null &&
                    BrowserRoute.Decide(target, chat.Id, Selected?.Id ?? "", activated: true, currentRow: IsCurrent()) is
                        { External: false } route)
                {
                    if (OpenBrowserPreview(route.Destination.OriginalString) == null)
                        ReportStatus("Could not open link in the browser pane.");
                    return;
                }
                await MarkdownLinkOpener(url);
                return;
            }

            var absolute = LocalFileLink.PathFromUri(target);
            if (absolute != null) absolute = LocalFileLink.ExplicitPath(absolute);
            if (absolute == null && (!IsRelativeLink(target) || !Path.IsPathFullyQualified(folder)))
            {
                ReportStatus("Could not open link. Use an HTTPS URL or a supported local file.");
                return;
            }

            if (ReplyImages.IsImageReference(target))
            {
                var image = await ReplyImages.ReadAsync(folder, target, request.Token, explicitClick: true);
                if (!IsCurrent()) return;
                if (image != null)
                {
                    replyImages[(row.Id, target)] = image;
                    ShowPreviewItem(chat, row.Id, -1, target, image);
                    RevealPreview?.Invoke();
                }
                else
                    ReportStatus(absolute == null ? "Could not open workspace image." : "Could not open local image.");
                return;
            }

            var document = absolute == null ? await MarkdownDocumentReader(folder, target, request.Token) :
                await WorkspaceDocument.ReadExplicitAsync(absolute, request.Token);
            if (!IsCurrent()) return;
            // Authorized, complete workspace HTML (WorkspaceDocument refuses oversized files rather
            // than truncating) renders in an isolated local preview under BrowserBeta. Otherwise,
            // or if the preview cannot open, the existing document tab is the fallback.
            // A validated explicit file:/// link qualifies only when it lies inside the current
            // workspace (component-wise, ordinal); it previews under its basename only.
            if (document != null && BrowserBeta && IsHtmlDocument(document) &&
                (absolute == null || IsInsideWorkspace(folder, absolute)) &&
                OpenHtmlPreview(absolute == null ? document : document with { Path = Path.GetFileName(absolute) }) != null)
                return;
            if (document != null)
                ShowDocument(chat, absolute == null ? folder : Path.GetDirectoryName(absolute)!, document);
            else
                ReportStatus(absolute == null ? "Could not open workspace document. The file may be missing, unsafe, or unsupported." :
                    "Could not open local document. The file may be missing, unsafe, or unsupported.");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or InvalidOperationException or Win32Exception or System.Security.SecurityException)
        {
            if (IsCurrent()) ReportStatus("Could not open link.");
        }
        finally
        {
            PropertyChanged -= OnWorkspaceChanged;
            if (markdownLinkRequest == request) markdownLinkRequest = null;
        }
    }

    private const int DocumentPreviewBlock = -3;
    private DocumentPreview? previewDocument;
    public DocumentPreview? PreviewDocument => previewDocument;
    public bool ShowingDocumentPreview => previewDocument != null;
    public bool ShowingImagePreview => !ShowingDocumentPreview && !ShowingToolPreview && !ShowingBrowserPreview;

    private void ShowDocument(ChatSummary chat, string folder, WorkspaceDocument document)
    {
        var items = previewItems.TryGetValue(chat.Id, out var list) ? list : previewItems[chat.Id] = [];
        var tab = items.FirstOrDefault(t => t.Document is { } d && d.Folder == folder &&
            string.Equals(d.Document.Path, document.Path, StringComparison.Ordinal));
        if (tab == null)
        {
            tab = new PreviewTab(Path.GetFileName(document.Path), "", DocumentPreviewBlock, active: false, document.Path)
            {
                Document = new(folder, document)
            };
            items.Add(tab);
        }
        else if (tab.Document is { } loaded)
        {
            if (loaded.Document.Text != document.Text || loaded.Document.IsMarkdown != document.IsMarkdown)
                tab.Document = new(folder, document, loaded.Offset);
            else if (document.Line is { } line)
                loaded.GoToLine(line);
        }
        activePreview = tab;
        PublishActiveBlock();
        RevealPreview?.Invoke();
    }

    private void PublishDocumentPreview()
    {
        var document = activePreview?.Document;
        if (!ReferenceEquals(previewDocument, document))
        {
            previewDocument = document;
            Changed(nameof(PreviewDocument));
            Changed(nameof(ShowingDocumentPreview));
        }
        Changed(nameof(ShowingImagePreview));
    }

    private void CancelMarkdownLinkRequest()
    {
        var request = markdownLinkRequest;
        markdownLinkRequest = null;
        request?.Cancel();
    }

    private static Uri? TryGetHttpsLink(string target)
    {
        if (!target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            target.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\') ||
            !Uri.TryCreate(target, UriKind.Absolute, out var url) || !url.IsWellFormedOriginalString() ||
            url.Scheme != Uri.UriSchemeHttps || url.Host.Length == 0 || url.UserInfo.Length != 0)
            return null;
        // An empty credential prefix is also unwanted (https://@host).
        var authority = target.AsSpan("https://".Length);
        var end = authority.IndexOfAny('/', '?', '#');
        if (end >= 0) authority = authority[..end];
        return authority.Contains('@') ? null : url;
    }

    /// True when the already-validated absolute path is strictly below the workspace folder.
    /// Compares whole path components with ordinal case, so a sibling such as "work-other"
    /// never matches "work". Both sides get the same fixed macOS /tmp alias; no links resolved.
    internal static bool IsInsideWorkspace(string folder, string absolute)
    {
        if (string.IsNullOrEmpty(folder) || !Path.IsPathFullyQualified(folder) ||
            !Path.IsPathFullyQualified(absolute)) return false;
        string[] Components(string path)
        {
            path = LocalFileLink.ExplicitPath(path);
            if (OperatingSystem.IsMacOS() && path == "/tmp") path = "/private/tmp";
            return path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Where(part => part.Length > 0).ToArray();
        }
        string[] root, file;
        try
        {
            root = Components(Path.GetFullPath(folder));
            file = Components(absolute);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        if (file.Length <= root.Length || file.Any(part => part is "." or "..")) return false;
        for (var i = 0; i < root.Length; i++)
            if (!string.Equals(root[i], file[i], StringComparison.Ordinal)) return false;
        return true;
    }

    private static bool IsRelativeLink(string target)
    {
        if (string.IsNullOrWhiteSpace(target) || target[0] is '/' or '\\' or '#' || target.Any(char.IsControl))
            return false;
        // A colon is only a line suffix, not a URI scheme, drive path or stream name.
        var colon = target.IndexOf(':');
        return colon < 0 || (colon > 1 && colon < target.Length - 1 &&
            target.AsSpan(colon + 1).IndexOfAnyExceptInRange('0', '9') < 0);
    }

    private static Task OpenInDefaultBrowser(Uri url)
    {
        using var process = Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
        return Task.CompletedTask;
    }
}
