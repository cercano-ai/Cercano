using System.Diagnostics;
using System.Globalization;

namespace Cercano.Desktop;

internal static class LocalAgent
{
    public static async Task<AgentSession> ConnectAsync(CancellationToken token, Func<string, Task<bool>>? takeover = null)
    {
        var output = await RunAsync(null, token);
        return await ConnectOutputAsync(output.Trim(), token, takeover);
    }

    internal static async Task<(string Repo, string Prompt)> DevelopmentAsync(string path, CancellationToken token)
    {
        var output = await RunAsync(path, token);
        using var result = System.Text.Json.JsonDocument.Parse(output);
        var repo = result.RootElement.GetProperty("repo").GetString();
        var prompt = result.RootElement.GetProperty("prompt").GetString();
        if (string.IsNullOrEmpty(repo) || !Path.IsPathFullyQualified(repo) || string.IsNullOrWhiteSpace(prompt))
            throw new InvalidDataException();
        return (repo, prompt);
    }

    private static async Task<string> RunAsync(string? repo, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var name = OperatingSystem.IsWindows() ? "desktop-launch.exe" : "desktop-launch";
        using var helper = new Process { StartInfo = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, name))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        }};
        if (repo != null)
        {
            // LaunchServices can start the app at /. Let the shared resolver walk
            // up from the bundle only when there is no caller-selected checkout.
            if (repo.Length == 0 && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CERCANO_REPO")) &&
                Path.GetPathRoot(Environment.CurrentDirectory) == Environment.CurrentDirectory)
                helper.StartInfo.WorkingDirectory = AppContext.BaseDirectory;

            helper.StartInfo.ArgumentList.Add("--dev-repo");
            helper.StartInfo.ArgumentList.Add(repo);
        }
        if (!helper.Start()) throw new IOException("Cannot start local agent launcher.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            var output = await helper.StandardOutput.ReadToEndAsync(timeout.Token);
            await helper.WaitForExitAsync(timeout.Token);
            if (helper.ExitCode != 0) throw new IOException("Local agent unavailable.");
            return output;
        }
        catch (OperationCanceledException)
        {
            // The agent is shared. Stop only the short-lived discovery process.
            if (!helper.HasExited) helper.Kill(entireProcessTree: false);
            throw;
        }
    }

    internal static async Task<AgentSession> ConnectOutputAsync(string output, CancellationToken token, Func<string, Task<bool>>? takeover = null)
    {
        if (ushort.TryParse(output, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port != 0)
            return await AgentSession.AttachAsync($"localhost:{port}", token);

        using var result = System.Text.Json.JsonDocument.Parse(output);
        if (result.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !result.RootElement.TryGetProperty("session", out var path) ||
            path.GetString() is not string file || !Path.IsPathFullyQualified(file))
            throw new InvalidDataException("Invalid installed session.");
        return await AgentSession.AttachPinnedAsync(file, token, installed: true, takeover: takeover);
    }
}
