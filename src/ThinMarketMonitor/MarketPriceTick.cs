using System.Globalization;
using System.Text.Json;

namespace ThinMarketMonitor;

internal static class MarketPriceTick
{
    public static decimal? Read(Venue venue, bool spot, JsonElement row) => venue switch
    {
        Venue.Binance or Venue.Alpha or Venue.Aster => BinanceFilter(row),
        Venue.Weex => BinanceFilter(row) ?? Places(row, "pricePrecision"),
        Venue.Bybit when row.TryGetProperty("priceFilter", out var filter) => Increment(filter, "tickSize"),
        Venue.Okx => Increment(row, "tickSz"),
        Venue.Gate => spot ? Places(row, "precision") : Increment(row, "order_price_round"),
        Venue.KuCoin => Increment(row, spot ? "priceIncrement" : "tickSize"),
        Venue.Bitget => spot ? Places(row, "pricePrecision") : Places(row, "pricePlace") * Increment(row, "priceEndStep"),
        Venue.Mexc => spot ? Places(row, "quotePrecision") : Increment(row, "priceUnit"),
        Venue.Htx => spot ? Places(row, "price-precision") : Increment(row, "price_tick"),
        Venue.Kraken => spot ? Increment(row, "tick_size") ?? Places(row, "pair_decimals") : Increment(row, "tickSize"),
        Venue.BitMart => spot ? Places(row, "price_max_precision") : Increment(row, "price_precision"),
        Venue.Lighter => Places(row, "supported_price_decimals"),
        _ => null
    };

    private static decimal? BinanceFilter(JsonElement row)
    {
        if (row.TryGetProperty("filters", out var filters) && filters.ValueKind == JsonValueKind.Array)
            foreach (var filter in filters.EnumerateArray())
                if (filter.Optional("filterType") == "PRICE_FILTER") return Increment(filter, "tickSize");
        return null;
    }

    private static decimal? Increment(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object &&
        decimal.TryParse(row.Optional(name), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal step) && step > 0
            ? step : null;

    private static decimal? Places(JsonElement row, string name)
    {
        if (!int.TryParse(row.Optional(name), NumberStyles.None, CultureInfo.InvariantCulture, out int places) ||
            places is < 0 or > 28) return null;
        decimal step = 1;
        for (int i = 0; i < places; i++) step /= 10m;
        return step;
    }
}
