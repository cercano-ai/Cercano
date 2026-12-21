using Avalonia.Controls;
using Avalonia.Media;
using Grpc.Core;
using System.Text.RegularExpressions;

namespace Cercano.Desktop;

internal interface IOllamaEndpoint { string Address { get; } }
public sealed partial class AgentSession : IOllamaEndpoint { }

internal sealed partial class RuntimeSettings
{
    private readonly TextBox endpoint = new() { Name = "OllamaAddress", PlaceholderText = "http://localhost:11434", IsUndoEnabled = false };
    private readonly Button reviewAddress = new() { Content = "Review address" };
    private readonly StackPanel ollama = new() { Spacing = 10, IsVisible = false };
    private string savedAddress = "";

    // Check original syntax before Uri can normalize away paths or escaped characters.
    [GeneratedRegex(@"\Ahttps?://(?<host>[a-zA-Z0-9.-]+|\[[0-9a-fA-F:.]+\])(?::[0-9]{1,5})?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlainAddress();

    internal static bool IsPlainAddress(string value)
    {
        if (value.Length > 280 || !value.All(char.IsAscii)) return false;
        var match = PlainAddress().Match(value);
        return match.Success && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Port > 0 &&
            uri.HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6 &&
            string.Equals(match.Groups["host"].Value, uri.Host, StringComparison.OrdinalIgnoreCase);
    }

    private void InitializeAddress()
    {
        ollama.Children.Add(new TextBlock { Text = "Ollama server address" });
        ollama.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = "Use http:// or https://, a host and an optional port. The agent logs this address and shares it with connected clients. Do not enter credentials." });
        ollama.Children.Add(endpoint);
        ollama.Children.Add(reviewAddress);
        reviewAddress.Click += (_, _) => ReviewAddress();
    }

    private void ReviewAddress()
    {
        var captured = scope;
        var token = page;
        if (!ollama.IsVisible || !runtime.IsEnabled || captured.Viewing ||
            captured.Session is not IGeneralConfigSession { IsPinned: false } session || session is not IOllamaEndpoint host) return;
        var agentAddress = host.Address;
        var target = endpoint.Text ?? "";
        if (!IsPlainAddress(target)) { status.Text = "Enter a plain HTTP or HTTPS address without credentials, path, query or fragment."; return; }
        if (target == savedAddress) { status.Text = "Address unchanged."; return; }
        bool Current() => page == token && !token.IsCancellationRequested && !captured.Lifetime.IsCancellationRequested &&
            captured.Matches(workspace.CaptureGeneralScope()) && !session.IsPinned && agentAddress == host.Address &&
            runtime.SelectedItem as string == "ollama";
        if (!Current()) return;
        runtime.IsEnabled = apply.IsEnabled = ollama.IsEnabled = false;
        status.Text = "";
        var confirm = new Button { Content = "Confirm address" };
        var cancel = new Button { Content = "Cancel" };
        review.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = $"Change the Ollama destination on {agentAddress} to {target}? This affects all clients. Prompts may go to that server. Saving does not switch runtimes." });
        review.Children.Add(cancel);
        review.Children.Add(confirm);
        void Restore() { runtime.IsEnabled = true; UpdateButton(); }
        cancel.Click += (_, _) => { if (Current() && review.Children.Contains(cancel)) Restore(); };
        confirm.Click += async (_, _) =>
        {
            if (!Current() || !review.Children.Contains(confirm) || endpoint.Text != target) return;
            review.Children.Clear();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token, captured.Lifetime);
            status.Text = "Checking address…";
            try
            {
                var latest = await session.ReadGeneralConfigAsync(request.Token);
                if (!Current()) return;
                if (latest.OllamaUrl != savedAddress || latest.OpenRuntime != previous)
                {
                    status.Text = "Runtime settings changed. Reopen this page before saving.";
                    return;
                }
                var result = await session.UpdateGeneralConfigAsync(new() { OllamaUrl = target }, request.Token);
                if (!Current()) return;
                if (result.Success && (await session.ReadGeneralConfigAsync(request.Token)).OllamaUrl == target)
                {
                    if (!Current()) return;
                    savedAddress = target;
                    status.Text = "Ollama address saved. Connection not tested.";
                    Restore();
                    return;
                }
            }
            catch (Exception e) when (e is RpcException or IOException or OperationCanceledException or InvalidOperationException) { }
            if (Current()) status.Text = "Address change not confirmed. Reopen this page to check.";
        };
    }
}
