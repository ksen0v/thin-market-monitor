using System.Net.Http;

namespace ThinMarketMonitor;

public partial class MainWindow
{
    private readonly Dictionary<MarketSource, Catalog> playerCatalogs = [];
    private DateTimeOffset nextPlayerCatalogRefresh;
    private bool loadingPlayerCatalogs;

    private async Task RefreshPlayerCatalogs()
    {
        if (!playerWorkspace || !watchingNetwork || playerPanel == null || stop.IsCancellationRequested ||
            loadingPlayerCatalogs || DateTimeOffset.UtcNow < nextPlayerCatalogRefresh) return;

        loadingPlayerCatalogs = true;
        try
        {
            await Task.WhenAll(ExchangeApi.AdditionalPlayerSources.Select(async source =>
            {
                var catalog = await api.LoadCatalog(source, stop.Token);
                if (stop.IsCancellationRequested) return;
                playerCatalogs[source] = catalog.ReuseSnapshot(playerCatalogs.GetValueOrDefault(source));
                playerPanel?.SetCatalogs(playerCatalogs);
            }));
        }
        catch (Exception ex) when (stop.IsCancellationRequested &&
            ex is OperationCanceledException or ObjectDisposedException or HttpRequestException) { }
        finally
        {
            bool retry = playerCatalogs.Values.Any(catalog => catalog.ConnectionFailed);
            nextPlayerCatalogRefresh = DateTimeOffset.UtcNow.AddSeconds(retry ? 30 : 300);
            loadingPlayerCatalogs = false;
        }
    }
}
