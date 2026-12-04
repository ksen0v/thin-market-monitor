using System.IO;
using System.Net.WebSockets;
using System.Text.Json;

namespace ThinMarketMonitor;

internal sealed partial class PlayerPanel
{
    private readonly HashSet<MarketSource> bitMartUnavailable = [];
    private readonly Dictionary<(string Asset, MarketSource Source), (Market[] Markets, DateTimeOffset Until)> bitMartLookup = [];
    private CancellationTokenSource? bitMartRequest;
    private string? bitMartSearching;

    private void RefreshBitMartLookup()
    {
        if (selectedCoin == null) MarketEmpty.Text = "Выберите монету из списка";
        string? asset = selectedCoin is { } coin
            ? coin.Key == coin.Label ? coin.Label : null
            : Search.Text.Trim().ToUpperInvariant();
        AssetSummary.ToolTip = bitMartUnavailable.Count > 0 ? "При недоступном каталоге BitMart плеер проверяет монету по публичному потоку." : null;
        if (asset == null || !PlayerStreams.PlayerBitMartSymbol(asset) || bitMartUnavailable.Count == 0)
        {
            bitMartRequest?.Cancel();
            return;
        }
        var sources = bitMartUnavailable.Where(source => !bitMartLookup.TryGetValue((asset, source), out var cached) ||
            cached.Until <= DateTimeOffset.UtcNow).ToArray();
        if (sources.Length == 0)
        {
            if (asset != bitMartSearching) bitMartRequest?.Cancel();
            return;
        }
        if (selectedCoin == null) MarketEmpty.Text = "Ищем рынки BitMart…";
        if (asset == bitMartSearching && bitMartRequest?.IsCancellationRequested == false) return;
        bitMartRequest?.Cancel();
        var request = new CancellationTokenSource();
        (bitMartRequest, bitMartSearching) = (request, asset);
        var quotes = selectedCoin?.Markets.Select(market => market.Quote).Distinct(StringComparer.Ordinal).ToArray() ?? [];
        _ = FindBitMart(asset, sources, quotes, request);
    }

    private async Task FindBitMart(string asset, MarketSource[] sources, string[] quotes, CancellationTokenSource request)
    {
        try
        {
            await Task.Delay(600, request.Token);
            var results = await Task.WhenAll(sources.Select(async source =>
            {
                try
                {
                    var markets = await PlayerStreams.FindBitMartMarkets(source, asset, quotes, request.Token);
                    return (Source: source, Markets: markets, Until: DateTimeOffset.UtcNow.AddMinutes(4));
                }
                catch (Exception ex) when (!request.IsCancellationRequested &&
                    ex is IOException or WebSocketException or JsonException or OperationCanceledException)
                {
                    return (Source: source, Markets: Array.Empty<Market>(), Until: DateTimeOffset.UtcNow.AddSeconds(25));
                }
            }));
            if (request.IsCancellationRequested || disposed) return;
            foreach (var item in results)
                bitMartLookup[(asset, item.Source)] = (item.Markets, item.Until);
            if (ReferenceEquals(bitMartRequest, request)) (bitMartRequest, bitMartSearching) = (null, null);
            RebuildCoins();
        }
        catch (Exception ex) when (request.IsCancellationRequested &&
            ex is OperationCanceledException or IOException or WebSocketException) { }
        finally
        {
            if (ReferenceEquals(bitMartRequest, request)) (bitMartRequest, bitMartSearching) = (null, null);
            request.Dispose();
        }
    }
}
