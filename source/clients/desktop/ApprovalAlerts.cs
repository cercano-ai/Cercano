using System.Runtime.InteropServices;
using Avalonia.Controls;
using static Cercano.Desktop.SettingsUi;

namespace Cercano.Desktop;

public sealed class ApprovalAlerts(string path, Func<Task<bool>> request, Action notify, Func<bool> background)
{
    public bool Enabled { get; private set; } = File.Exists(path);
    private bool busy;

    public async Task<bool> SetAsync(bool enable)
    {
        if (busy) return false;
        if (Enabled == enable) return true;
        busy = true;
        try
        {
            if (enable)
            {
                if (!await request()) return false;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var marker = File.Open(path, FileMode.CreateNew, FileAccess.Write);
            }
            else File.Delete(path);
            Enabled = enable;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
        finally { busy = false; }
    }

    public void Pending()
    {
        if (Enabled && background() && File.Exists(path)) notify();
    }
}

internal static class MacAlerts
{
    private delegate void Response(int allowed);
    private static TaskCompletionSource<bool>? pending;
    private static readonly Response Callback = allowed => Interlocked.Exchange(ref pending, null)?.TrySetResult(allowed == 1);
    [DllImport("libCercanoAlerts.dylib")] private static extern void cercano_request(Response callback);
    [DllImport("libCercanoAlerts.dylib")] private static extern void cercano_notify();

    private static Task<bool> Request()
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref pending, result, null) != null) return Task.FromResult(false);
        try { cercano_request(Callback); }
        catch { Interlocked.CompareExchange(ref pending, null, result); throw; }
        return result.Task;
    }

    internal static ApprovalAlerts? For(Window window)
    {
        if (!OperatingSystem.IsMacOS() || !File.Exists(Path.Combine(AppContext.BaseDirectory, "libCercanoAlerts.dylib"))) return null;
        return new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Cercano", "approval-alerts.enabled"), Request, () =>
        {
            try { cercano_notify(); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        }, () => !window.IsActive);
    }
}

public sealed partial class WorkspaceViewModel
{
    public ApprovalAlerts? Alerts { get; set; }
    public bool HasHiddenApproval => prompts.Keys.Any(c => !muted.ContainsKey(c) && (c != selected?.Id || !MainVisible));
    public void ReviewApproval()
    {
        var chat = history.FirstOrDefault(c => prompts.ContainsKey(c.Id) && !muted.ContainsKey(c.Id) && (c.Id != selected?.Id || !MainVisible));
        if (chat == null) return;
        Selected = chat;
        ShowMain();
    }
}

public sealed partial class GeneralSettings
{
    private static Control AlertGroup(ApprovalAlerts? alerts)
    {
        if (alerts == null) return new Border { IsVisible = false };
        var toggle = Switch();
        toggle.IsChecked = alerts.Enabled;
        var note = Text("");
        note.IsVisible = false;
        toggle.Click += async (_, _) =>
        {
            toggle.IsEnabled = false;
            var saved = await alerts.SetAsync(toggle.IsChecked == true);
            toggle.IsChecked = alerts.Enabled;
            note.Text = saved ? "" : "Could not change alerts. Check macOS notification permissions and local storage.";
            note.IsVisible = !saved;
            toggle.IsEnabled = true;
        };
        return Group("This Mac", Row("Approval alerts", "When Cercano is in the background, show only “Cercano needs your attention”.", toggle), note);
    }
}
