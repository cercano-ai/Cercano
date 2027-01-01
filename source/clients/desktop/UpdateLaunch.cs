using System.Diagnostics;

namespace Cercano.Desktop;

public sealed partial class AgentSession
{
    internal DraftTarget? DesktopDraftTarget => pin?.DesktopDraftTarget;
    internal string DesktopStore => pin?.StoreIdentity ?? throw new InvalidOperationException();
}

internal static class UpdateLaunch
{
    const string RestartKey = "CERCANO_DESKTOP_RESTART";

    // Only a source-built app at the launcher’s stable location can update itself.
    // Never use an agent-supplied working folder as a build script location.
    internal static string? Project(string executableDirectory)
    {
        var directory = new DirectoryInfo(executableDirectory);
        if (directory.Name != "MacOS" || directory.Parent?.Name != "Contents" ||
            directory.Parent.Parent?.Name != "Cercano.app" || directory.Parent.Parent.Parent?.Name != "bin") return null;
        var project = directory.Parent.Parent.Parent.Parent?.FullName;
        return project != null && File.Exists(Path.Combine(project, "update-desktop.py")) ? project : null;
    }

    internal static async Task StartAsync(string project, string store, string chat, bool daylight,
        Func<bool> current, CancellationToken token, Action<string> report, UpdateHandoff? handoff = null,
        Func<HandoffChat[]>? captureDrafts = null, string? viewedChat = null)
    {
        var output = new UpdateOutput();
        try { await RunAsync(project, store, chat, daylight, current, token, report, handoff, captureDrafts, viewedChat, output); }
        catch (Exception error) when (!token.IsCancellationRequested) { throw UpdateFailure.From(error, output.Step, output.Operation); }
    }

    // Records which updater process operation is in flight; cleared only when it succeeds.
    internal static async Task During(UpdateOutput diagnostics, UpdateOperation operation, Func<Task> action)
    {
        diagnostics.Operation = operation;
        await action();
        diagnostics.Operation = UpdateOperation.None;
    }

    private static async Task<T> During<T>(UpdateOutput diagnostics, UpdateOperation operation, Func<Task<T>> action)
    {
        diagnostics.Operation = operation;
        var result = await action();
        diagnostics.Operation = UpdateOperation.None;
        return result;
    }

    private static T Doing<T>(UpdateOutput diagnostics, UpdateOperation operation, Func<T> action)
    {
        diagnostics.Operation = operation;
        var result = action();
        diagnostics.Operation = UpdateOperation.None;
        return result;
    }

    private static async Task RunAsync(string project, string store, string chat, bool daylight,
        Func<bool> current, CancellationToken token, Action<string> report, UpdateHandoff? handoff,
        Func<HandoffChat[]>? captureDrafts, string? viewedChat, UpdateOutput diagnostics)
    {
        void RequireCurrent()
        {
            if (!current()) throw new UpdateFailure(diagnostics.Step, UpdateFailure.ChatChanged);
        }
        var state = Path.GetDirectoryName(store);
        if (state == null || !Path.IsPathFullyQualified(state) || Path.GetFileName(store) != "conversations.db")
            throw new UpdateFailure(UpdateStep.Preflight, "The agent state folder is not valid.");
        var build = new ProcessStartInfo("python3") { WorkingDirectory = project, UseShellExecute = false,
            RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true };
        build.ArgumentList.Add(Path.Combine(project, "update-desktop.py"));
        // The installed terminal launcher may point at main. Build the agent
        // and the app from the same source tree as this running bundle.
        var checkout = Path.GetFullPath(Path.Combine(project, "..", "..", ".."));
        build.Environment["CERCANO_REPO"] = checkout;
        build.Environment["CERCANO_DEVELOPMENT_STATE"] = state;
        using var process = Doing(diagnostics, UpdateOperation.StartProcess, () => Process.Start(build) ?? throw new IOException());
        Doing(diagnostics, UpdateOperation.CloseInput, () => { process.StandardInput.Close(); return true; });
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        await During(diagnostics, UpdateOperation.ReadProgress,
            () => ReadProgressAsync(process.StandardError, report, token, diagnostics.Observe));
        var output = await During(diagnostics, UpdateOperation.ReadResult, () => stdout);
        await During(diagnostics, UpdateOperation.WaitForExit, () => process.WaitForExitAsync(token));
        var selection = output.TrimEnd('\r','\n');
        if (process.ExitCode != 0) throw diagnostics.Failure(process.ExitCode);
        diagnostics.Step = UpdateStep.Validation;
        if (!Path.IsPathFullyQualified(selection) || Path.GetDirectoryName(selection) != Path.Combine(state, "selections"))
            throw new UpdateFailure(UpdateStep.Validation, "The updater returned an invalid agent session.");
        var replacement = PinnedHost.Load(selection, installed: true);
        if (replacement.StoreIdentity != store)
            throw new UpdateFailure(UpdateStep.Validation, "The new agent session uses a different conversation database.");
        RequireCurrent();
        token.ThrowIfCancellationRequested();
        diagnostics.Step = UpdateStep.Relaunch;
        string? placement = null;
        if (handoff != null)
        {
            // The new app opens on the active Space: wait for the user to come back
            // to this window, then re-check ownership because the wait is unbounded.
            try { await handoff.WaitForWindowAsync(current, report, token); }
            catch (InvalidOperationException) when (!current())
            { throw new UpdateFailure(UpdateStep.Relaunch, UpdateFailure.ChatChanged); }
            token.ThrowIfCancellationRequested();
            RequireCurrent();
            placement = await handoff.Placement();
            token.ThrowIfCancellationRequested();
        }
        report("Opening the updated app…");
        var open = new ProcessStartInfo(handoff?.Opener ?? "/usr/bin/open") { UseShellExecute = false };
        open.ArgumentList.Add("-n");
        void Forward(string name, string? value)
        {
            if (value == null) return;
            open.ArgumentList.Add("--env");
            open.ArgumentList.Add($"{name}={value}");
        }
        Forward(RestartKey, $"{Environment.ProcessId}:{chat}");
        Forward("CERCANO_DEVELOPMENT_STATE", state);
        Forward(WindowPlacement.Key, WindowPlacement.Parse(placement)?.Format());
        // The relaunched app starts at / under LaunchServices. Give /d the same
        // checkout that was just built, never an inherited CERCANO_REPO.
        Forward("CERCANO_REPO", checkout);
        foreach (var name in new[] { "CERCANO_DISABLE_CREDENTIALS", "CERCANO_DEVELOPMENT_CONFIG_AUTHORITY",
            "CERCANO_RUNTIME_ROOT", "PATH" }) Forward(name, Environment.GetEnvironmentVariable(name));
        open.ArgumentList.Add(Path.Combine(project, "bin", "Cercano.app"));
        open.ArgumentList.Add("--args");
        open.ArgumentList.Add("--dev-host");
        open.ArgumentList.Add(selection);
        if (daylight) open.ArgumentList.Add("--daylight");
        token.ThrowIfCancellationRequested();
        RequireCurrent();
        using var drafts = captureDrafts == null ? null :
            new UpdateDraftHandoff.Pending(selection, replacement.DesktopDraftTarget, chat, captureDrafts(), viewedChat);
        token.ThrowIfCancellationRequested();
        RequireCurrent();
        using var launch = Process.Start(open) ?? throw new IOException();
        // Once the opener has started, resolve whether it accepted the launch before
        // discarding the handoff. The replacement waits for this process to close.
        await launch.WaitForExitAsync();
        if (launch.ExitCode != 0)
            throw new UpdateFailure(UpdateStep.Relaunch, "macOS could not open the updated app.", launch.ExitCode);
        drafts?.Publish();
    }

    internal static async Task ReadProgressAsync(TextReader reader, Action<string> report, CancellationToken token,
        Action<string>? observe = null)
    {
        // Only show known stages, never raw diagnostics, paths or command arguments.
        while (await reader.ReadLineAsync(token) is { } line)
        {
            observe?.Invoke(line);
            switch (line)
            {
                case "cercano-update:desktop": report("Building the desktop app…"); break;
                case "cercano-update:agent": report("Building and starting the agent…"); break;
                case "cercano-update:validate": report("Checking the new agent session…"); break;
            }
        }
    }

    internal static async Task<string?> WaitForPreviousAsync(CancellationToken token)
    {
        var value = Environment.GetEnvironmentVariable(RestartKey);
        if (value == null) return null;
        Environment.SetEnvironmentVariable(RestartKey, null);
        var parts = value.Split(':', 2);
        if (parts.Length != 2 || !int.TryParse(parts[0], out var pid) || pid <= 0 ||
            pid == Environment.ProcessId || string.IsNullOrWhiteSpace(parts[1])) throw new InvalidDataException();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var previous = Process.GetProcessById(pid);
            await previous.WaitForExitAsync(budget.Token);
        }
        catch (ArgumentException) { /* The previous instance already closed. */ }
        return parts[1];
    }
}

public sealed partial class WorkspaceViewModel
{
    internal async Task RestoreUpdatedWorkspaceAsync(string owner, string? viewedChat)
    {
        // Only the pre-update owner may replace the launcher's temporary session.
        await RestoreUpdatedChatAsync(owner);
        if (viewedChat == null || viewedChat == owner) return;
        // Let A finish loading before switching away so its read is not interrupted.
        await HistoryLoaded;
        if (OwnerId != owner || Selected?.Id != owner ||
            Viewing || LostControl || ChangingChat || lifetime.IsCancellationRequested) return;

        // A viewed chat must already exist. Selection is read-only, never a resume.
        if (history.FirstOrDefault(chat => chat.Id == viewedChat) is not { } saved) return;
        Selected = saved;
        await HistoryLoaded;
    }

    internal async Task RestoreUpdatedChatAsync(string id)
    {
        var original = agent;
        await HistoryLoaded;
        if (original != agent || Viewing || lifetime.IsCancellationRequested || OwnerId == null ||
            OwnerId == id || ResumeOwner == null || Selected?.Id != OwnerId) return;
        var target = history.FirstOrDefault(chat => chat.Id == id);
        if (target == null)
        {
            target = new ChatSummary(id, "New chat", "", "");
            history = [target, ..history];
        }
        Selected = target;
        await HistoryLoaded;
        if (original == agent && Selected?.Id == id && CanResumeChat) await ChangeOwner(Selected);
    }
}
