using System.Diagnostics;
using System.Globalization;

namespace Cercano.Desktop;

internal static class LocalAgent
{
    public static async Task<AgentSession> ConnectAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var name = OperatingSystem.IsWindows() ? "desktop-launch.exe" : "desktop-launch";
        using var helper = new Process { StartInfo = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, name))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        }};
        if (!helper.Start()) throw new IOException("Cannot start local agent launcher.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            var output = await helper.StandardOutput.ReadToEndAsync(timeout.Token);
            await helper.WaitForExitAsync(timeout.Token);
            if (helper.ExitCode != 0) throw new IOException("Local agent unavailable.");
            return await ConnectOutputAsync(output.Trim(), token);
        }
        catch (OperationCanceledException)
        {
            // The agent is shared. Stop only the short-lived discovery process.
            if (!helper.HasExited) helper.Kill(entireProcessTree: false);
            throw;
        }
    }

    internal static async Task<AgentSession> ConnectOutputAsync(string output, CancellationToken token)
    {
        if (ushort.TryParse(output, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port != 0)
            return await AgentSession.AttachAsync($"localhost:{port}", token);

        using var result = System.Text.Json.JsonDocument.Parse(output);
        if (result.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !result.RootElement.TryGetProperty("session", out var path) ||
            path.GetString() is not string file || !Path.IsPathFullyQualified(file))
            throw new InvalidDataException("Invalid installed session.");
        return await AgentSession.AttachPinnedAsync(file, token, installed: true);
    }
}
