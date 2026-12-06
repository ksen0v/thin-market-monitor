using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json;

namespace ThinMarketMonitor;

internal sealed partial class ExchangeApi
{
    private const string BitgetInstruments = "https://api.bitget.com/api/v3/market/instruments?category=";
    // Some venues group listed ETFs with the underlying indices or commodities.
    private static readonly HashSet<string> KnownExchangeTradedFunds = new(StringComparer.Ordinal)
    {
        "AMDL", "AMZU", "ARKK", "ARTY", "BITO", "CONL", "DRAM", "EIDO", "EWT", "EWJ", "EWY", "EWZ", "EWZS",
        "GDX", "GLD", "IBIT", "IEFA", "IGV", "INDA", "IWM", "KODEX200", "KORU", "KSTR", "KWEB", "MAGS",
        "MSFU", "MSTU", "NVDL", "QQQ", "SHLD", "SLV", "SMH", "SOXL", "SOXS", "SOXX", "SPY", "SQQQ", "TBT",
        "TMF", "TQQQ", "TSLL", "TZA", "URNM", "USO", "UVXY", "XBI", "XLE", "XLF", "XLI", "XLK", "XLU", "XLV",
    };
    // The Lighter book catalog has no asset-class field. Scope its documented markets to the official deployer.
    // https://docs.lighter.xyz/trading/real-world-assets-rwas/market-specifications
    private static readonly HashSet<string> LighterStockFunds = new(StringComparer.Ordinal)
    {
        "AAPL", "AMD", "AMZN", "ANTHROPIC", "ASML", "BABA", "BB", "BMNR", "BOT", "CBRS", "COIN", "CRCL",
        "CRWV", "CXMT", "DELL", "DRAM", "EWY", "GEV", "GOOGL", "HOOD", "HYUNDAIUSD", "IBM", "INTC", "IWM",
        "LITE", "META", "MINIMAX", "MRNA", "MRVL", "MSFT", "MSTR", "MU", "NBIS", "NOW", "NVDA", "OPENAI",
        "ORCL", "OURA", "PLTR", "QQQ", "RKLB", "SAMSUNGUSD", "SHEIN", "SKHY", "SKHYNIXUSD", "SMIC", "SNDK",
        "SOXL", "SPCX", "SPY", "STABLECOINX", "STRC", "TENCENT", "TSLA", "TSM", "TTWO", "UNITREE",
        "WEN", "XIAOMI", "ZHIPU",
    };
    // The centralized catalogs use the exchange's listed asset code, not the ticker of an
    // independently deployed token. Hyperliquid and Lighter use their own asset identities.
    private static MarketKind ListedStablecoin(string asset) => asset switch
    {
        "USDT" or "USDC" or "DAI" or "USDE" or "USDS" or "USD1" or "USDD" or "FDUSD" or
            "TUSD" or "USDP" or "PYUSD" or "RLUSD" or "BUSD" or "USDF" or "USDG" or "USAT" => MarketKind.Stablecoin,
        "EURC" or "EURT" or "EURR" or "EURS" or "EURI" or "JPYC" or "GYEN" or "GBPT" =>
            MarketKind.Stablecoin | MarketKind.Currency,
        _ => MarketKind.None
    };

    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, MarketKind>> marketKinds = new(StringComparer.Ordinal);

    private async Task<IReadOnlyDictionary<string, MarketKind>> LoadMarketKinds(string key,
        Func<CancellationToken, Task<JsonElement>> fetch,
        Func<JsonElement, IEnumerable<(string Symbol, MarketKind Kinds)>> select, CancellationToken ct)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attempt.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var symbols = select(await fetch(attempt.Token)).Where(entry => entry.Kinds != MarketKind.None)
                .GroupBy(entry => entry.Symbol, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Aggregate(MarketKind.None, (kinds, entry) => kinds | entry.Kinds),
                    StringComparer.Ordinal);
            return marketKinds[key] = symbols;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException
                                   or InvalidOperationException or KeyNotFoundException or OperationCanceledException)
        {
            // Optional classification can fail independently of the instrument catalog.
            return marketKinds.GetValueOrDefault(key) ?? new Dictionary<string, MarketKind>(StringComparer.Ordinal);
        }
    }

    private Task<IReadOnlyDictionary<string, MarketKind>> BitgetInstrumentKinds(string product, CancellationToken ct) =>
        LoadMarketKinds(BitgetInstruments + product, token => Get(BitgetInstruments + product, token),
            root => Envelope(root, "00000").EnumerateArray()
                .Select(row => (row.Str("symbol"), KindFromClass(row.Optional("instrumentType")))), ct);

    private Task<IReadOnlyDictionary<string, MarketKind>> GateAssetKinds(CancellationToken ct) =>
        LoadMarketKinds(Gate + "currencies", token => Get(Gate + "currencies", token), rows =>
            rows.EnumerateArray().Select(row =>
            {
                string asset = Asset(row.Str("currency"));
                var kinds = KindsFromTags(row, "category");
                if (row.TryGetProperty("tokenized_security_info", out var info) && info.ValueKind == JsonValueKind.Object &&
                    info.Optional("underlying").Length > 0) kinds |= MarketKind.StockOrFund;
                if ((asset, row.Optional("name")) is ("USD", "US Dollar") or ("EUR", "Euro") or
                    ("GBP", "Pound Sterling") or ("HKD", "Hong Kong Dollar") or ("AED", "UAE Dirham"))
                    kinds |= MarketKind.Currency;
                return (asset, kinds);
            }), ct);

    private Task<IReadOnlyDictionary<string, MarketKind>> HyperPerpKinds(CancellationToken ct) =>
        LoadMarketKinds("hyperliquid:perpCategories", token => HyperInfo("perpCategories", token),
            DecodeHyperPerpKinds, ct);

    internal static IEnumerable<(string Symbol, MarketKind Kinds)> DecodeHyperPerpKinds(JsonElement entries) => entries.EnumerateArray()
        .Where(entry => entry.ValueKind == JsonValueKind.Array && entry.GetArrayLength() == 2)
        .Select(entry => (entry[0].Str(), KindFromClass(entry[1].Str())))
        .Where(entry => entry.Item2 != MarketKind.None);

    private static Market WithMarketKinds(Market market, MarketKind kinds)
    {
        if (kinds == MarketKind.None) return market;
        var ids = market.Identifiers ?? new();
        return market with { Identifiers = ids with { Kinds = ids.Kinds | kinds } };
    }

    private static MarketIdentifiers? SpotKinds(Venue venue, JsonElement row, string asset)
    {
        bool leveraged = venue switch
        {
            Venue.Gate => LeveragedAssetName.IsMatch(row.Optional("base_name")),
            Venue.Bybit => LeveragedAssetName.IsMatch(row.Optional("symbolType")),
            Venue.Htx => row.Optional("tags").Split(',').Contains("etp", StringComparer.OrdinalIgnoreCase),
            _ => false
        };
        var kinds = venue switch
        {
            Venue.Bybit => KindFromClass(row.Optional("symbolType")),
            Venue.Okx when row.Optional("instCategory") == "3" => MarketKind.StockOrFund,
            Venue.KuCoin => KindFromClass(row.Optional("market")),
            Venue.Bitget => KindFromClass(row.Optional("instrumentType")),
            Venue.Mexc when HasTag(row, "conceptPlates", tag => tag == "Tokenized Stocks") => MarketKind.StockOrFund,
            Venue.Mexc when asset == "U" && HasTag(row, "conceptPlates", tag => tag == "Stablecoins") => MarketKind.Stablecoin,
            Venue.Htx => row.Optional("tags").Split(',').Aggregate(MarketKind.None, (value, tag) => value | KindFromClass(tag)),
            _ => MarketKind.None
        };
        if (venue != Venue.Alpha) kinds |= ListedStablecoin(asset);
        // These spot catalogs supply exact fiat base assets. A fiat quote or a market group
        // such as KuCoin FIAT does not identify the base.
        if ((venue, asset) is (Venue.Binance, "EUR" or "GBP") or
            (Venue.Mexc, "USD" or "EUR" or "BRL" or "PLN" or "MXN" or "COP" or "ARS") ||
            venue == Venue.Htx && asset is ("EUR" or "GBP") &&
                row.Optional("tags").Split(',').Contains("fiat", StringComparer.OrdinalIgnoreCase))
            kinds |= MarketKind.Currency;
        return leveraged || kinds != MarketKind.None ? new(LeveragedToken: leveraged, Kinds: kinds) : null;
    }

    private static MarketKind ContractKinds(Venue venue, JsonElement row, string baseCoin)
    {
        bool tradFi = row.Optional("contractType") == "TRADIFI_PERPETUAL";
        var kinds = venue switch
        {
            Venue.Binance when tradFi => KindFromClass(row.Optional("underlyingType")),
            Venue.Bybit => KindFromClass(row.Optional("symbolType")),
            Venue.Okx when row.Optional("instCategory") == "3" => baseCoin is "US100" or "US500"
                ? MarketKind.Index : MarketKind.StockOrFund,
            Venue.Bitget => KindFromClass(row.Optional("instrumentType")),
            Venue.KuCoin => KindFromClass(row.Optional("assetClass")) |
                (row.Optional("subMarketType") == "US.STOCK" ? MarketKind.StockOrFund : MarketKind.None),
            Venue.Gate => KnownExchangeTradedFunds.Contains(baseCoin) && row.Optional("contract_type") is ("indices" or "metals")
                ? MarketKind.StockOrFund : KindFromClass(row.Optional("contract_type")),
            Venue.Mexc => MexcContractKinds(row, baseCoin),
            Venue.Kraken => KindFromClass(row.Optional("category")),
            Venue.Htx => HtxContractKinds(row, baseCoin),
            Venue.Weex when tradFi => baseCoin == "US30" ? MarketKind.Index :
                KnownExchangeTradedFunds.Contains(baseCoin) && row.Optional("underlyingType") is ("Indices" or "Metals")
                    ? MarketKind.StockOrFund : KindFromClass(row.Optional("underlyingType")),
            _ => MarketKind.None
        };
        return (kinds & (MarketKind.StockOrFund | MarketKind.Index)) != 0 ? kinds : kinds | ListedStablecoin(baseCoin);
    }

    private static MarketKind MexcContractKinds(JsonElement row, string asset)
    {
        bool index = HasTag(row, "conceptPlate", tag => tag == "mc-trade-zone-stockindex");
        bool stock = HasTag(row, "conceptPlate", tag => tag == "mc-trade-zone-ETF") ||
            HasTag(row, "conceptPlate", tag => tag == "mc-trade-zone-Stock") &&
                (!index || KnownExchangeTradedFunds.Contains(asset) || asset == "QQQSTOCK");
        var kinds = stock ? MarketKind.StockOrFund : index ? MarketKind.Index : MarketKind.None;
        if (HasTag(row, "conceptPlate", tag => tag == "mc-trade-zone-Forex")) kinds |= MarketKind.Currency;
        return kinds;
    }

    private static MarketKind HtxContractKinds(JsonElement row, string asset)
    {
        var kinds = KindsFromTags(row, "labels");
        if (KnownExchangeTradedFunds.Contains(asset) && HasTag(row, "labels", tag => tag is "indices" or "commodities"))
            kinds = (kinds & ~MarketKind.Index) | MarketKind.StockOrFund;
        if (row.Optional("contract_type") == "swap" &&
            row.Optional("contract_code") is "EURUSD-USDT" or "GBPUSD-USDT" or "USDJPY-USDT")
            kinds |= MarketKind.Currency;
        return kinds;
    }

    private static MarketKind LighterKinds(bool spot, string asset, string deployer, string baseId)
    {
        if (spot && baseId == "3" && asset == "USDC") return MarketKind.Stablecoin;
        if (deployer != "lighter") return MarketKind.None;
        if (spot) return asset is "RHSPY" or "RHQQQ" ? MarketKind.StockOrFund : MarketKind.None;
        return asset switch
        {
            "US500" or "US100" => MarketKind.Index,
            "EURUSD" or "GBPUSD" or "USDJPY" => MarketKind.Currency,
            _ => LighterStockFunds.Contains(asset) ? MarketKind.StockOrFund : MarketKind.None
        };
    }

    private static MarketKind HyperSpotKinds(JsonElement token, string asset)
    {
        if (asset == "USDC" && token.Optional("index") == "0" && IsTrue(token, "isCanonical")) return MarketKind.Stablecoin;
        // HyperCore allows independent spot deployments with identical names.
        return (asset, token.Optional("tokenId").ToLowerInvariant()) switch
        {
            ("USDE", "0x2e6d84f2d7ca82e6581e03523e4389f7") or
            ("USDT0", "0x25faedc3f054130dbb4e4203aca63567") => MarketKind.Stablecoin,
            _ => MarketKind.None
        };
    }

    private static MarketKind KindFromClass(string label) => label.ToLowerInvariant() switch
    {
        "stock" or "stocks" or "xstocks" or "gstocks" or "ondo-stocks" or "etf" or "etfs" or "fund" or "funds" or
            "equity" or "equities" or "cn_equity" or "hk_equity" or "kr_equity" or "preipo" or "pre-ipo" => MarketKind.StockOrFund,
        "index" or "indices" => MarketKind.Index,
        "fx" or "forex" => MarketKind.Currency,
        "stablecoin" or "stablecoins" => MarketKind.Stablecoin,
        _ => MarketKind.None
    };

    private static MarketKind KindsFromTags(JsonElement row, string field) =>
        row.TryGetProperty(field, out var tags) && tags.ValueKind == JsonValueKind.Array
            ? tags.EnumerateArray().Aggregate(MarketKind.None, (kinds, tag) => kinds | KindFromClass(tag.Str()))
            : MarketKind.None;

    private static bool HasTag(JsonElement row, string field, Func<string, bool> matches) =>
        row.TryGetProperty(field, out var tags) && tags.ValueKind == JsonValueKind.Array &&
        tags.EnumerateArray().Any(tag => matches(tag.Str()));
}
