using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace ThinMarketMonitor;

internal sealed partial class PlayerStreams
{
    private static async Task BitMart(PlayerMarket source, PlayerFeedSink sink, CancellationToken ct)
    {
        bool spot = source.Market.Contract == null;
        string symbol = source.Market.StreamSymbol;
        string book = spot ? $"spot/depth/increase100:{symbol}" : $"futures/depthIncrease50:{symbol}@100ms";
        string trades = $"{(spot ? "spot" : "futures")}/trade:{symbol}";
        await using var socket = new PlayerSocket(ct);
        await socket.Connect(BitMartSocket(spot));
        await socket.Send(BitMartSubscribe(spot, [book, trades]));
        socket.Ping(() => spot ? (object)"ping" : new { action = "ping" });
        var subscription = new PlayerSubscription(source, sink);
        var initial = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested)
        {
            using var message = await socket.Json(InitialTimeout(initial, subscription.Ready && sink.TradesReady), deflate: spot);
            var root = message.RootElement;
            if (root.ValueKind != JsonValueKind.Object) continue;
            if (Id(root, "errorCode") != null || Id(root, "error_code") != null)
                throw new IOException(Id(root, "errorMessage") ?? Id(root, "error_message") ?? "BitMart отклонил подписку");
            Reject(root);
            if ((spot && root.Optional("topic") == trades && root.Optional("event") == "subscribe") ||
                (!spot && root.Optional("group") == trades && root.Optional("action") == "subscribe" && Flag(root, "success")))
                sink.ReadyTrades();
            if (!root.TryGetProperty("data", out var data)) continue;
            string channel = root.Optional(spot ? "table" : "group");
            if ((spot && channel == "spot/depth/increase100") || (!spot && channel == book))
            {
                if (spot)
                {
                    foreach (var row in data.EnumerateArray())
                        if (row.Str("symbol") == symbol) subscription.Range(DecodeBitMartBook(row, true));
                }
                else if (data.Str("symbol") == symbol) subscription.Range(DecodeBitMartBook(data, false));
            }
            else if ((spot && channel == "spot/trade") || (!spot && channel == trades))
                sink.Trades(data.EnumerateArray().Where(row => row.Str("symbol") == symbol)
                    .Select(row => DecodeBitMartTrade(row, spot)));
        }
    }

    internal static string BitMartSocket(bool spot) => spot
        ? "wss://ws-manager-compress.bitmart.com/api?protocol=1.1"
        : "wss://openapi-ws-v2.bitmart.com/api?protocol=1.1";

    internal static object BitMartSubscribe(bool spot, string[] topics) => spot
        ? new { op = "subscribe", args = topics }
        : new { action = "subscribe", args = topics };

    internal static async Task<Market[]> FindBitMartMarkets(MarketSource source, string asset, string[] quotes, CancellationToken ct)
    {
        bool spot = source.Segment == Segment.Spot;
        var markets = quotes.Where(quote => PlayerBitMartSymbol(quote) && quote != asset)
            .Concat(spot ? ["USDT", "USDC", "BTC", "ETH"] : ["USDT", "USDC", "USD"])
            .Where(quote => quote != asset).Distinct(StringComparer.Ordinal)
            .Select(quote => new Market(Venue.BitMart, spot ? $"{asset}_{quote}" : asset + quote, asset, quote,
                spot ? null : new("usdm", Multiplier: 0, Perpetual: true))).ToArray();
        if (markets.Length == 0) return [];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        var confirmed = new List<Market>();
        await using var socket = new PlayerSocket(limit.Token);
        var pending = markets.ToDictionary(market => $"{(spot ? "spot" : "futures")}/ticker:{market.Symbol}");
        try
        {
            await socket.Connect(BitMartSocket(spot)).ConfigureAwait(false);
            foreach (var batch in pending.Keys.Chunk(20))
                await socket.Send(BitMartSubscribe(spot, batch)).ConfigureAwait(false);
            while (pending.Count != 0)
            {
                using var message = await socket.Json(deflate: spot).ConfigureAwait(false);
                var root = message.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (spot)
                {
                    if (root.Optional("event") == "subscribe" && pending.Remove(root.Optional("topic"), out var spotMarket))
                        confirmed.Add(spotMarket);
                    else if (root.Optional("event") is var status && status.StartsWith("subscribe:", StringComparison.Ordinal))
                        pending.Remove(status["subscribe:".Length..]);
                }
                else if (root.Optional("action") == "subscribe" && pending.Remove(root.Optional("group"), out var futuresMarket) &&
                    Flag(root, "success"))
                    confirmed.Add(futuresMarket);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && limit.IsCancellationRequested && confirmed.Count > 0) { }
        return confirmed.ToArray();
    }

    internal static bool PlayerBitMartSymbol(string value) =>
        value.Length is > 0 and <= 25 && value.All(char.IsAsciiLetterOrDigit);

    internal static PlayerEvent DecodeBitMartBook(JsonElement row, bool spot)
    {
        var kind = row.Str("type") switch
        {
            "snapshot" => PlayerEventKind.BookSnapshot,
            "update" => PlayerEventKind.BookDelta,
            _ => throw new JsonException("Неизвестный тип обновления стакана BitMart")
        };
        long sequence = RequiredId(row, "version");
        return new(kind, ExchangeTime: Microseconds(row, "ms_t"), Sequence: sequence, FirstSequence: sequence,
            Bids: ReadSide("bids"), Asks: ReadSide("asks"));

        PlayerLevel[] ReadSide(string side) => spot ? Levels(row.GetProperty(side)) : Levels(row.GetProperty(side), "price", "vol");
    }

    internal static PlayerPrint DecodeBitMartTrade(JsonElement row, bool spot)
    {
        if (spot)
            return new(Number(row, "price"), Number(row, "size"), Microseconds(row, "ms_t"), Side(row.Optional("side")),
                Id(row, "trade_id") ?? Id(row, "id"));
        var side = row.TryGetProperty("m", out var maker) ? maker.ValueKind switch
        {
            JsonValueKind.True => PlayerSide.Sell,
            JsonValueKind.False => PlayerSide.Buy,
            _ => PlayerSide.Unknown
        } : PlayerSide.Unknown;
        return new(Number(row, "deal_price"), Number(row, "deal_vol"), IsoTime(row, "created_at"), side, Id(row, "trade_id"));
    }
}
