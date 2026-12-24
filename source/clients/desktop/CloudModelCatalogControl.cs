using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Cercano.Desktop;

public sealed partial class CloudAccounts
{
    // Read-only catalog browsing. There is deliberately no write path here; the
    // list only fetches and renders the saved profile's available models.
    private CancellationTokenSource? catalogFetch;
    private int catalogGeneration;

    private void AddCatalog(CloudAccount account, CancellationToken token)
    {
        if (workspace.LoginSession is not { CanLogin: true } session || session is not ICloudModelCatalogSession service) return;
        var show = new Button { Content = "Available models" };
        var listing = new StackPanel { Spacing = 4, Margin = new Thickness(16, 0, 0, 0), IsVisible = false };
        inventory.Children.Add(show);
        inventory.Children.Add(listing);
        bool Current() => !token.IsCancellationRequested && workspace.LoginSession == session &&
            inventory.Children.Contains(show) && attempt == null;
        show.Click += async (_, _) =>
        {
            if (!Current() || catalogFetch != null) return;
            var generation = ++catalogGeneration;
            var fetch = CancellationTokenSource.CreateLinkedTokenSource(token, workspace.LoginLifetime);
            catalogFetch = fetch;
            show.IsEnabled = false;
            status.Text = "Loading available models…";
            listing.Children.Clear();
            listing.IsVisible = true;
            listing.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "Loading available models…" });
            var result = new CloudModelCatalogResult([], true);
            try { result = await service.ModelsAsync(account.Name, fetch.Token); }
            catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or IOException or Grpc.Core.RpcException) { }
            finally
            {
                if (catalogFetch == fetch) catalogFetch = null;
                fetch.Dispose();
            }
            if (!Current()) return;
            if (result.Failed)
            {
                // The agent's wording never reaches the interface; the button stays
                // enabled so the fetch can simply be retried.
                status.Text = "Could not load available models. Try again.";
                listing.Children.Clear();
                listing.IsVisible = false;
            }
            else
            {
                status.Text = "";
                RenderCatalog(listing, result.Models);
            }
            show.IsEnabled = true;
        };
    }

    private static void RenderCatalog(StackPanel listing, IReadOnlyList<CloudModelSummary> models)
    {
        listing.Children.Clear();
        listing.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"Available models ({models.Count})" });
        foreach (var model in models)
        {
            listing.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"{model.DisplayName}  ·  {model.Id}" });
            listing.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75, Text = DescribeDetails(model) });
        }
    }

    private static string DescribeDetails(CloudModelSummary model)
    {
        string Mark(CloudModelCapability capability) => capability switch
        {
            CloudModelCapability.Supported => "✓",
            CloudModelCapability.Unsupported => "—",
            _ => "?",
        };
        var details = $"{DescribeContext(model.ContextLength)} · Chat {Mark(model.Chat)} · Tools {Mark(model.Tools)}" +
            $" · Vision {Mark(model.Vision)} · Reasoning {Mark(model.Reasoning)} · {DescribePrices(model.PriceIn, model.PriceOut)}";
        if (model.Deprecated)
        {
            details += " · Deprecated";
            if (model.RetirementAt.Length != 0) details += $" until {model.RetirementAt}";
            if (model.ReplacedBy.Length != 0) details += $" → use {model.ReplacedBy}";
        }
        return details;
    }

    private static string DescribeContext(long contextLength) =>
        contextLength > 0 ? $"{contextLength.ToString("N0", CultureInfo.InvariantCulture)} tokens" : "context unknown";

    private static string DescribePrices(long? priceIn, long? priceOut)
    {
        static string Format(long? micros) => micros is long value
            ? $"${(value / 1_000_000.0).ToString("0.####", CultureInfo.InvariantCulture)}"
            : "unknown";
        return $"In {Format(priceIn)} / Out {Format(priceOut)} per 1M tokens";
    }
}
