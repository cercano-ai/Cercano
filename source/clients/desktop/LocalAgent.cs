using System.Diagnostics;
using System.Globalization;

namespace Cercano.Desktop;

internal static class LocalAgent
{
    public static async Task<string> DiscoverAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var name = OperatingSystem.IsWindows() ? "desktop-launch.exe" : "desktop-launch";
        using var helper = new Process { StartInfo = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, name))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        }};
        if (!helper.Start()) throw new IOException("Cannot start local agent launcher.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var output = await helper.StandardOutput.ReadToEndAsync(timeout.Token);
            await helper.WaitForExitAsync(timeout.Token);
            if (helper.ExitCode != 0 || !ushort.TryParse(output.Trim(), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var port) || port == 0)
                throw new IOException("Local agent unavailable.");
            return $"localhost:{port}";
        }
        catch (OperationCanceledException)
        {
            // The agent is shared. Stop only the short-lived discovery process.
            if (!helper.HasExited) helper.Kill(entireProcessTree: false);
            throw;
        }
    }
}
