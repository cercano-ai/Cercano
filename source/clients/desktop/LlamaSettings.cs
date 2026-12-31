using Avalonia.Controls;
using Avalonia.Automation;
using Grpc.Core;
using static Cercano.Desktop.SettingsUi;

namespace Cercano.Desktop;

internal sealed partial class RuntimeSettings
{
    private sealed record Option(string Value, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly StackPanel llama = new() { Spacing = 8, IsVisible = false };
    private readonly ComboBox contextSize = Choice(new() { Name = "LlamaContextSize" });
    private readonly ComboBox gpuLayers = Choice(new() { Name = "LlamaGpuLayers" });
    private readonly Button saveLlama = ActionButton(new() { Content = "Save llama-server settings" }, ActionKind.Primary);
    private readonly TextBlock llamaNote = Text("");
    private (string Context, string Gpu)? baseline;

    private void InitializeLlama()
    {
        contextSize.SelectionChanged += (_, _) => UpdateLlama();
        gpuLayers.SelectionChanged += (_, _) => UpdateLlama();
        llama.Children.Add(Group("llama-server",
            Row("Context window (tokens)", "Maximum tokens for the local model.", contextSize),
            Row("GPU offload", "Choose how many layers run on the GPU.", gpuLayers),
            Stack(10, llamaNote, saveLlama)));
        saveLlama.Click += async (_, _) => await SaveLlamaAsync();
    }

    private void LoadLlama(Agent.GetConfigResponse config)
    {
        static void Fill(ComboBox picker, string value, List<Option> choices)
        {
            if (!choices.Any(o => o.Value == value)) choices.Add(new(value, value));
            picker.ItemsSource = choices;
            picker.SelectedItem = choices.Single(o => o.Value == value);
        }
        baseline = null;
        contextSize.ItemsSource = gpuLayers.ItemsSource = null;
        llamaNote.Text = "This agent does not report llama-server settings.";
        if (!config.SupportsLlamaSettings || config.LlamaContextSize == "" || config.LlamaGpuLayers == "") return;
        Fill(contextSize, config.LlamaContextSize, [new("auto", "Automatic"), new("8192", "8,192"),
            new("16384", "16,384"), new("32768", "32,768"), new("65536", "65,536")]);
        Fill(gpuLayers, config.LlamaGpuLayers, [new("auto", "Automatic"), new("all", "All layers"), new("0", "CPU only")]);
        baseline = (config.LlamaContextSize, config.LlamaGpuLayers);
        llamaNote.Text = "These settings affect all clients after an agent restart. Larger windows and more GPU layers use more memory.";
    }

    private void UpdateLlama()
    {
        llama.IsVisible = runtime.SelectedItem as string == "llama_server";
        llama.IsEnabled = runtime.IsEnabled && baseline != null && Allows("llama_context_size", "llama_gpu_layers");
        saveLlama.IsEnabled = llama.IsEnabled && contextSize.SelectedItem is Option size &&
            gpuLayers.SelectedItem is Option gpu && baseline != (size.Value, gpu.Value);
    }

    private async Task SaveLlamaAsync()
    {
        var captured = scope;
        var token = page;
        bool Current() => token == page && !token.IsCancellationRequested && !captured.Lifetime.IsCancellationRequested &&
            captured.Matches(workspace.CaptureGeneralScope());
        if (!Current() || captured.Viewing || captured.Session is not IGeneralConfigSession { IsPinned: false } session ||
            !llama.IsVisible || !saveLlama.IsEnabled || baseline is not { } old ||
            contextSize.SelectedItem is not Option size || gpuLayers.SelectedItem is not Option gpu) return;
        var patch = new Agent.UpdateConfigRequest();
        if (old.Context != size.Value) patch.LlamaContextSize = size.Value;
        if (old.Gpu != gpu.Value) patch.LlamaGpuLayers = gpu.Value;
        bool Matches(Agent.GetConfigResponse c, string context, string layers) => c.SupportsLlamaSettings &&
            (patch.LlamaContextSize == "" || c.LlamaContextSize == context) &&
            (patch.LlamaGpuLayers == "" || c.LlamaGpuLayers == layers);
        review.Children.Clear();
        Lock();
        status.Text = "Checking llama-server settings…";
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, captured.Lifetime);
        try
        {
            var latest = await session.ReadGeneralConfigAsync(request.Token);
            if (!Current()) return;
            if (!Matches(latest, old.Context, old.Gpu))
            {
                status.Text = "Settings changed. Reopen Runtime before saving.";
                return;
            }
            var result = await session.UpdateGeneralConfigAsync(patch, request.Token);
            if (!Current()) return;
            if (!result.Success) throw new InvalidOperationException();
            var saved = await session.ReadGeneralConfigAsync(request.Token);
            if (!Current()) return;
            if (!Matches(saved, size.Value, gpu.Value)) throw new InvalidOperationException();
            LoadLlama(saved);
            Unlock();
            status.Text = "Saved llama-server settings. Restart the agent to apply them. Runtime selection was not changed.";
        }
        catch (Exception e) when (e is RpcException or IOException or OperationCanceledException or InvalidOperationException)
        {
            if (Current()) status.Text = "Save not confirmed. Reopen Runtime to check the agent settings.";
        }
    }
}
