using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Layout;
using Grpc.Core;
using static Cercano.Desktop.SettingsUi;

namespace Cercano.Desktop;

internal interface IRuntimeProbe
{
    Task<bool> ReadyAsync(string runtime, CancellationToken token);
}

public sealed partial class AgentSession : IRuntimeProbe
{
    async Task<bool> IRuntimeProbe.ReadyAsync(string runtime, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        using var call = client.GetOpenRuntimeStatusAsync(new() { Runtime = runtime },
            deadline: DateTime.UtcNow.AddSeconds(3), cancellationToken: request.Token);
        var status = (await call.ResponseAsync.ConfigureAwait(false)).Status;
        return status is { Ok: true } && status.Runtime == runtime;
    }
}

internal static class RuntimeConfig
{
    internal static readonly string[] Names = ["ollama", "llama_server", "mistralrs"];

    internal static async Task<bool> ApplyAsync(IGeneralConfigSession session, string previous, string target, CancellationToken token)
    {
        if (session.IsPinned || !Names.Contains(previous) || !Names.Contains(target) || previous == target) return false;
        if (target != "ollama" && (session is not IRuntimeProbe probe || !await probe.ReadyAsync(target, token))) return false;
        token.ThrowIfCancellationRequested();
        var result = await session.UpdateGeneralConfigAsync(new() { OpenRuntime = target }, token);
        return result.Success && (await session.ReadGeneralConfigAsync(token)).OpenRuntime == target;
    }
}

internal sealed partial class RuntimeSettings : UserControl, ISettingsPage
{
    private readonly WorkspaceViewModel workspace;
    private readonly Action? openModels;
    private readonly ComboBox runtime = Choice(new() { ItemsSource = RuntimeConfig.Names });
    private readonly Button apply = ActionButton(new() { Content = "Save runtime" }, "Gold", "Create");
    private readonly TextBlock status = Text("", 14, "Body");
    private readonly Button install = ActionButton(new() { Content = "Install llama-server…", IsVisible = false }, "Cyan");
    private readonly StackPanel review = new() { Spacing = 10 };
    private bool hiddenAddress;
    private string? previous;
    private bool editable;
    private ConfigAccess? access;
    private GeneralScope scope;
    private CancellationToken page;

    public RuntimeSettings(WorkspaceViewModel workspace, Action? openModels = null)
    {
        this.workspace = workspace;
        this.openModels = openModels;
        InitializeAddress();
        InitializeLlama();
        InitializeMistral();
        var page = Page("Runtime", "Configure the inference engine that serves local tasks on the selected agent.",
            Group("Local inference",
                Row("Runtime", "Used by tier 3. Changes require an agent restart. Saving does not restart the agent.", runtime),
                Flow(apply, install)),
            review, status, ollama, llama, mistral);
        if (openModels != null)
        {
            var models = ActionButton(new() { Content = "Local models  →" }, "Cyan");
            models.Click += (_, _) => openModels();
            page.Children.Add(Row("Model assignments", "Choose models for text, vision and embeddings.", models));
        }
        Content = page;
        install.Click += (_, _) => ReviewInstall();
        runtime.SelectionChanged += (_, _) => UpdateButton();
        apply.Click += async (_, _) => await RunAsync(true);
    }

    private void Lock()
    {
        editable = runtime.IsEnabled = apply.IsEnabled = install.IsVisible = ollama.IsEnabled = false;
        UpdateLlama();
        UpdateMistral();
    }

    // Only settings that need an agent restart are read only on a pinned host, as in the terminal.
    private void Unlock()
    {
        editable = true;
        runtime.IsEnabled = scope.Session is IGeneralConfigSession { IsPinned: false } && Allows("open_runtime");
        UpdateButton();
    }

    private bool Allows(params string[] fields) => access?.Allows(fields) == true;

    private void UpdateButton()
    {
        review.Children.Clear();
        UpdateLlama();
        UpdateMistral();
        ollama.IsVisible = runtime.SelectedItem as string == "ollama";
        ollama.IsEnabled = editable && Allows("ollama_url") && scope.Session is IOllamaEndpoint && !hiddenAddress;
        apply.IsEnabled = runtime.IsEnabled && previous != null &&
            runtime.SelectedItem is string target && target != previous;
        install.IsVisible = runtime.IsEnabled && runtime.SelectedItem as string == "llama_server" &&
            scope.Session is IRuntimeInstaller and IRuntimeProbe;
    }

    private void ReviewInstall()
    {
        var captured = scope;
        var token = page;
        if (!install.IsVisible || captured.Viewing || captured.Session is not IGeneralConfigSession { IsPinned: false }
            || captured.Session is not IRuntimeInstaller installer || captured.Session is not IRuntimeProbe probe) return;
        var address = installer.Address;
        bool Current() => page == token && !token.IsCancellationRequested && !captured.Lifetime.IsCancellationRequested &&
            captured.Matches(workspace.CaptureGeneralScope()) && installer.Address == address &&
            runtime.SelectedItem as string == "llama_server";
        if (!Current()) return;
        Lock();
        var cancel = ActionButton(new() { Content = "Cancel" }, "Body");
        var confirm = ActionButton(new() { Content = "Confirm installation" }, "Gold", "Create");
        review.Children.Add(Text($"Install llama-server on {address}? The agent will run its package manager on that computer. " +
            "This can change shared runtime settings. Leaving this page can interrupt installation without undoing changes.", 14, "Body"));
        review.Children.Add(cancel);
        review.Children.Add(confirm);
        cancel.Click += (_, _) => { if (Current() && review.Children.Contains(cancel)) Unlock(); };
        confirm.Click += async (_, _) =>
        {
            if (!Current() || !review.Children.Contains(confirm)) return;
            review.Children.Clear();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token, captured.Lifetime);
            var streaming = true;
            var progress = new Progress<int>(count =>
            {
                if (streaming && Current()) status.Text = $"Installing llama-server… {count} updates received.";
            });
            status.Text = "Installing llama-server…";
            var outcome = "Installation not confirmed. Check the agent before trying again.";
            try
            {
                var installed = await installer.InstallLlamaAsync(progress, request.Token);
                streaming = false;
                if (!Current()) return;
                status.Text = "Checking llama-server readiness…";
                var ready = await probe.ReadyAsync("llama_server", request.Token);
                outcome = (installed ? "Installation complete. " : "Installation not confirmed. ") +
                    (ready ? "llama-server is ready." : "llama-server is not ready. Check runtime setup.");
            }
            catch (Exception e) when (e is RpcException or IOException or OperationCanceledException or InvalidOperationException) { }
            finally
            {
                streaming = false;
                if (Current()) { status.Text = outcome; Unlock(); }
            }
        };
    }

    public Task RefreshAsync(CancellationToken token)
    {
        scope = workspace.CaptureGeneralScope();
        page = token;
        return RunAsync(false);
    }

    private async Task RunAsync(bool save)
    {
        var captured = scope;
        var token = page;
        bool Current() => token == page && !token.IsCancellationRequested && !captured.Lifetime.IsCancellationRequested &&
            captured.Matches(workspace.CaptureGeneralScope());
        if (save && (!apply.IsEnabled || !Current())) return;
        var target = runtime.SelectedItem as string;
        review.Children.Clear();
        Lock();
        status.Text = "Runtime unavailable.";
        if (!save) { runtime.SelectedIndex = -1; endpoint.Text = savedAddress = ""; }
        if (!Current() || captured.Viewing || captured.Session is not IGeneralConfigSession session) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, captured.Lifetime);
        try
        {
            status.Text = save ? "Checking runtime…" : "Reading runtime…";
            if (save)
            {
                var applied = await RuntimeConfig.ApplyAsync(session, previous!, target!, request.Token);
                if (!Current()) return;
                if (!applied)
                {
                    status.Text = "Change not confirmed. Check runtime setup and reopen this page.";
                    return;
                }
                previous = target;
                status.Text = "Saved. Restart the agent to use the new runtime.";
            }
            else
            {
                var config = await session.ReadGeneralConfigAsync(request.Token);
                if (!Current()) return;
                if (!RuntimeConfig.Names.Contains(config.OpenRuntime)) { status.Text = "Unsupported runtime."; return; }
                access = ConfigAccess.Read(config, session.IsPinned);
                LoadLlama(config);
                LoadMistral(config);
                hiddenAddress = config.OllamaUrl.Length > 0 && !IsPlainAddress(config.OllamaUrl);
                savedAddress = hiddenAddress ? "" : config.OllamaUrl;
                endpoint.Text = savedAddress;
                endpoint.PlaceholderText = hiddenAddress
                    ? "Nonstandard address hidden. Edit outside the desktop app." : "http://localhost:11434";
                runtime.SelectedItem = previous = config.OpenRuntime;
                status.Text = !Allows("ollama_url") ? "This agent does not accept changes to runtime settings." :
                    session.IsPinned ? "This session cannot restart the agent. Runtime selection and llama-server settings are read only." : "";
            }
            Unlock();
        }
        catch (Exception e) when (e is RpcException or IOException or OperationCanceledException or InvalidOperationException)
        {
            if (Current()) status.Text = save ? "Change not confirmed. Reopen this page to check." : "Runtime unavailable.";
        }
    }
}
