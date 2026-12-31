using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Grpc.Core;
using static Cercano.Desktop.SettingsUi;

namespace Cercano.Desktop;

// The terminal's mistral.rs launch settings, shown only while mistral.rs is the saved runtime.
internal sealed partial class RuntimeSettings
{
    private sealed record MistralValues(string Attention, string Fraction, string Megabytes, string Isq)
    {
        internal static MistralValues Read(Agent.GetConfigResponse config) => new(
            config.MistralrsPagedAttn == "" ? "auto" : config.MistralrsPagedAttn, config.MistralrsPaMemoryFraction,
            config.MistralrsPaMemoryMb, config.MistralrsIsq);
    }

    private static readonly string[] AttentionModes = ["auto", "on", "off"];
    private readonly StackPanel mistral = new() { Spacing = 8, IsVisible = false };
    private readonly ComboBox attention = Choice(new() { Name = "MistralPagedAttention", ItemsSource = AttentionModes });
    private readonly TextBox fraction = Field(new() { Name = "MistralMemoryFraction", PlaceholderText = "Not set" });
    private readonly TextBox megabytes = Field(new() { Name = "MistralMemoryMb", PlaceholderText = "Not set" });
    private readonly TextBox isq = Field(new() { Name = "MistralIsq", PlaceholderText = "Not set", MaxLength = 32 });
    private readonly Button saveMistral = ActionButton(new() { Content = "Save mistral.rs settings" }, ActionKind.Primary);
    private MistralValues? mistralBaseline;

    private void InitializeMistral()
    {
        mistral.Children.Add(Group("mistral.rs",
            Row("Paged attention", "", attention),
            Row("Cache memory fraction (up to 1)", "", fraction),
            Row("Cache memory limit (MB, overrides the fraction)", "", megabytes),
            Row("In-place quantization, for example Q4K", "", isq),
            Stack(10, Text("These settings affect all clients. Saving can restart a running mistral.rs server. " +
                "A change to only the memory limit applies at the next start. Leave a field empty to clear it."), saveMistral)));
        attention.SelectionChanged += (_, _) => UpdateMistral();
        foreach (var box in new[] { fraction, megabytes, isq }) box.TextChanged += (_, _) => UpdateMistral();
        saveMistral.Click += async (_, _) => await SaveMistralAsync();
    }

    private void LoadMistral(Agent.GetConfigResponse config)
    {
        mistralBaseline = null;
        if (!config.SupportsLlamaSettings) return; // Field 34 is newer than every mistral.rs field.
        var saved = MistralValues.Read(config);
        attention.SelectedItem = saved.Attention;
        fraction.Text = saved.Fraction;
        megabytes.Text = saved.Megabytes;
        isq.Text = saved.Isq;
        mistralBaseline = saved;
    }

    private MistralValues MistralDraft() => new(attention.SelectedItem as string ?? mistralBaseline?.Attention ?? "auto",
        fraction.Text?.Trim() ?? "", megabytes.Text?.Trim() ?? "", isq.Text?.Trim() ?? "");

    private void UpdateMistral()
    {
        mistral.IsVisible = previous == "mistralrs" && runtime.SelectedItem as string == "mistralrs" && mistralBaseline != null;
        mistral.IsEnabled = editable && mistralBaseline != null &&
            Allows("mistralrs_paged_attn", "mistralrs_pa_memory_fraction", "mistralrs_pa_memory_mb", "mistralrs_isq");
        saveMistral.IsEnabled = mistral.IsEnabled && MistralDraft() != mistralBaseline;
    }

    private async Task SaveMistralAsync()
    {
        var captured = scope;
        var token = page;
        bool Current() => token == page && !token.IsCancellationRequested && !captured.Lifetime.IsCancellationRequested &&
            captured.Matches(workspace.CaptureGeneralScope());
        if (!Current() || captured.Viewing || captured.Session is not IGeneralConfigSession session ||
            !mistral.IsVisible || !saveMistral.IsEnabled || mistralBaseline is not { } old) return;
        var draft = MistralDraft();
        if (draft.Fraction != old.Fraction && draft.Fraction != "" && !(double.TryParse(draft.Fraction, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var share) && share is > 0 and <= 1))
        { status.Text = "Enter a memory fraction greater than 0 and no more than 1."; return; }
        if (draft.Megabytes != old.Megabytes && draft.Megabytes != "")
        {
            if (!int.TryParse(draft.Megabytes, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) || limit <= 0)
            { status.Text = "Enter the memory limit as a whole number of MB."; return; }
            draft = draft with { Megabytes = limit.ToString(CultureInfo.InvariantCulture) };
        }
        if (draft.Isq == "-") draft = draft with { Isq = "" };
        static string Change(string before, string after) => before == after ? "" : after == "" ? "-" : after;
        var patch = new Agent.UpdateConfigRequest
        {
            MistralrsPagedAttn = Change(old.Attention, draft.Attention), MistralrsPaMemoryFraction = Change(old.Fraction, draft.Fraction),
            MistralrsPaMemoryMb = Change(old.Megabytes, draft.Megabytes), MistralrsIsq = Change(old.Isq, draft.Isq)
        };
        if (patch.CalculateSize() == 0) { status.Text = "Settings unchanged."; return; }
        review.Children.Clear();
        Lock();
        status.Text = "Checking mistral.rs settings…";
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, captured.Lifetime);
        try
        {
            var latest = await session.ReadGeneralConfigAsync(request.Token);
            if (!Current()) return;
            if (latest.OpenRuntime != "mistralrs" || MistralValues.Read(latest) != old)
            {
                status.Text = "Settings changed. Reopen Runtime before saving.";
                return;
            }
            var result = await session.UpdateGeneralConfigAsync(patch, request.Token);
            if (!Current()) return;
            if (!result.Success) throw new InvalidOperationException();
            var saved = await session.ReadGeneralConfigAsync(request.Token);
            if (!Current()) return;
            if (MistralValues.Read(saved) != draft) throw new InvalidOperationException();
            LoadMistral(saved);
            Unlock();
            status.Text = "Saved mistral.rs settings.";
        }
        catch (Exception e) when (e is RpcException or IOException or OperationCanceledException or InvalidOperationException)
        {
            if (Current()) status.Text = "Save not confirmed. Reopen Runtime to check the agent settings.";
        }
    }
}
