using System.Text.Json;

namespace ThinMarketMonitor;

internal sealed partial class ExchangeApi
{
    private const string AsterSpot = "https://sapi.asterdex.com/api/v3/";
    private const string AsterFutures = "https://fapi.asterdex.com/fapi/v3/";
    private const string BitMartSpot = "https://api-cloud.bitmart.com/spot/v1/symbols/details";
    private const string BitMartFutures = "https://api-cloud-v2.bitmart.com/contract/public/details";

    internal static readonly MarketSource[] AdditionalPlayerSources =
        [new(Venue.Aster), new(Venue.Aster, Segment.Futures), new(Venue.BitMart), new(Venue.BitMart, Segment.Futures)];

    private async Task<Market[]> LoadPlayerMarkets(MarketSource source, CancellationToken ct)
    {
        bool spot = source.Segment == Segment.Spot;
        var root = await Get(source.Venue == Venue.Aster ? (spot ? AsterSpot : AsterFutures) + "exchangeInfo" :
            spot ? BitMartSpot : BitMartFutures, ct);
        return DecodePlayerMarkets(source, root);
    }

    internal static Market[] DecodePlayerMarkets(MarketSource source, JsonElement root)
    {
        bool spot = source.Segment == Segment.Spot;
        if (source.Venue == Venue.Aster)
            return Validate(root.GetProperty("symbols").EnumerateArray().Where(row => row.Optional("status") == "TRADING")
                .Select(row => new Market(source.Venue, row.Str("symbol"), Asset(row.Str("baseAsset")), Asset(row.Str("quoteAsset")),
                    spot ? null : new("usdm", Perpetual: row.Optional("contractType") == "PERPETUAL"))
                    { PriceTick = MarketPriceTick.Read(source.Venue, spot, row) }));

        var data = Envelope(root, "1000");
        return Validate(data.GetProperty("symbols").EnumerateArray()
            .Where(row => row.Optional(spot ? "trade_status" : "status").Equals("trading", StringComparison.OrdinalIgnoreCase))
            .Select(row => new Market(source.Venue, row.Str("symbol"), Asset(row.Str("base_currency")), Asset(row.Str("quote_currency")),
                spot ? null : new("usdm", row.Number("contract_size"), Perpetual: row.Optional("product_type") == "1"))
                { PriceTick = MarketPriceTick.Read(source.Venue, spot, row) }));
    }
}
