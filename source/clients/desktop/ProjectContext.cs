using System.Text;
using Avalonia.Platform.Storage;

namespace Cercano.Desktop;

public partial class MainWindow
{
    private async Task<Stream?> ChooseProjectContext()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Open local .cercano/context.md",
            FileTypeFilter = [new("Project context") { Patterns = ["context.md"] }]
        });
        if (files.Count == 0) return null;
        using var file = files.Single();
        return await file.OpenReadAsync();
    }

    // The suggested default name follows the terminal (source/clients/cli/internal/ui/
    // export_view.go:455 and model.go:5409); the picker's overwrite prompt is the only
    // overwrite protection.
    private async Task<string?> ChooseExportTarget(string suggested)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save export",
            SuggestedFileName = suggested,
            FileTypeChoices = [new("Export")
            {
                Patterns = suggested.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? ["*.zip"] : ["*.json"]
            }]
        });
        return file?.TryGetLocalPath();
    }
}

public sealed partial class WorkspaceViewModel
{
    public Func<Task<Stream?>>? PickProjectContext { get; set; }
    public string? ProjectContextText { get; private set; }
    public bool ShowingProjectContext => ProjectContextText != null;
    private bool openingContext;
    private bool ContextCommand => Draft.Trim() == "/context";

    public void CloseProjectContext() => DisplayContext(null);

    private void DisplayContext(string? text)
    {
        ProjectContextText = text;
        Changed(nameof(ProjectContextText));
        Changed(nameof(ShowingProjectContext));
    }

    private async Task OpenProjectContext()
    {
        if (PickProjectContext is not { } pick || openingContext) return;
        var rows = Transcript;
        var draft = Draft;
        bool Current() => rows == Transcript && draft == Draft && MainVisible && !Viewing && !lifetime.IsCancellationRequested;
        openingContext = true;
        UpdateActions();
        try
        {
            await using var stream = await pick();
            if (stream == null || !Current()) return;
            const int limit = 1024 * 1024;
            var data = new byte[limit + 1];
            int count = await stream.ReadAtLeastAsync(data, data.Length, false, lifetime);
            if (!Current()) return;
            if (count > limit) { DisplayContext("Project context exceeds 1 MiB."); return; }
            var text = new UTF8Encoding(false, true).GetString(data, 0, count).TrimStart('\uFEFF');
            Draft = "";
            DisplayContext(text.Length == 0 ? "The project context file is empty." : text);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException or NotSupportedException or InvalidOperationException)
        {
            if (Current()) DisplayContext("Cannot read local context.md. Select a UTF-8 text file.");
        }
        finally { openingContext = false; UpdateActions(); }
    }
}
