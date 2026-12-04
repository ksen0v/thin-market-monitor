using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace ThinMarketMonitor;

internal sealed partial class ExchangeApi
{
    internal async Task<JsonElement> PlayerSeed(PlayerMarket source, CancellationToken ct)
    {
        var m = source.Market;
        string symbol = Uri.EscapeDataString(m.RestSymbol);
        string address = m.Venue switch
        {
            Venue.Bybit => Bybit + $"full_orderbook?category={m.Contract?.Product ?? "spot"}&symbol={symbol}",
            Venue.Binance when m.Contract == null => $"https://data-api.binance.vision/api/v3/depth?symbol={symbol}&limit={source.Depth}",
            Venue.Aster => (m.Contract == null ? AsterSpot : AsterFutures) + $"depth?symbol={symbol}&limit={source.Depth}",
            _ => DensityUrl(m, source.Depth)
        };
        var root = await Get(address, ct);
        return m.Venue switch
        {
            Venue.Bybit => BybitResult(root),
            Venue.Alpha => Envelope(root, "000000"),
            Venue.Mexc when m.Contract != null => Envelope(root, "0"),
            _ => root
        };
    }

    internal Task<JsonElement> PlayerOrderSnapshot(Market market, int limit, CancellationToken ct) =>
        Get(DensityUrl(market, limit), ct);
}

internal sealed partial class PlayerStreams
{
    private static async Task ConnectBinance(PlayerSocket socket, Market market, string stream, bool depth)
    {
        if (market.Venue == Venue.Aster)
        {
            string asterHost = market.Contract == null ? "wss://sstream.asterdex.com" : "wss://fstream.asterdex.com";
            await socket.Connect(asterHost + "/stream?streams=" + stream);
            return;
        }
        if (market.Venue == Venue.Alpha)
        {
            await socket.Connect("wss://nbstream.binance.com/w3w/wsa/stream/stream");
            await socket.Send(new { method = "SUBSCRIBE", @params = new[] { stream }, id = 1 });
            var since = Stopwatch.StartNew();
            while (true)
            {
                using var json = await socket.Json(InitialTimeout(since, false));
                var ack = json.RootElement;
                Reject(ack);
                if (ack.Optional("id") == "1" && ack.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Null)
                    return;
                if (ack.Optional("code").Length != 0) throw new IOException(ack.Optional("msg"));
            }
        }
        string host = market.Contract?.Product switch
        {
            "usdm" => depth ? "wss://fstream.binance.com/public/ws/" : "wss://fstream.binance.com/market/ws/",
            "coinm" => "wss://dstream.binance.com/ws/",
            _ => "wss://data-stream.binance.vision/ws/"
        };
        await socket.Connect(host + stream);
    }

    private static JsonElement BinanceData(JsonElement message) =>
        message.TryGetProperty("data", out var data) ? data : message;

    private async Task BinanceBook(PlayerMarket source, PlayerFeedSink sink, CancellationToken ct)
    {
        var market = source.Market;
        string symbol = market.StreamSymbol.ToLowerInvariant();
        await using var socket = new PlayerSocket(ct);
        bool alpha = market.Venue == Venue.Alpha;
        // Aster spot also reports pu; U may skip IDs even when the feed is continuous.
        bool bridgeWithPrevious = alpha || market.Venue == Venue.Aster;
        await ConnectBinance(socket, market, symbol + (alpha ? "@fulldepth@100ms" : "@depth@100ms"), depth: true);
        // The socket is already subscribed by its URL. Messages continue queuing on it during the REST request.
        var seed = await api.PlayerSeed(source, socket.Token);
        long last = RequiredId(seed, "lastUpdateId");
        sink.Book(Book(true, seed, "bids", "asks", OptionalTime(seed, "T") ?? OptionalTime(seed, "E"), last));
        bool bridged = false;
        while (true)
        {
            using var json = await socket.Json(100_000);
            Reject(json.RootElement);
            var row = BinanceData(json.RootElement);
            if (row.Optional("e") == "serverShutdown") throw new IOException("Биржа перезапускает поток");
            if (row.Optional("e") != "depthUpdate" || !row.Optional("s").Equals(market.StreamSymbol, StringComparison.OrdinalIgnoreCase))
                continue;
            var entry = Book(false, row, "b", "a", OptionalTime(row, "T") ?? OptionalTime(row, "E"),
                RequiredId(row, "u"), RequiredId(row, "U"), MaybeId(row, "pu"));
            if (!bridgeWithPrevious && market.Contract == null)
            {
                if (!ApplyRange(entry, last)) continue;
            }
            else if (!AcceptBinanceLinked(entry, last, bridged, bridgeWithPrevious)) continue;
            last = entry.Sequence!.Value;
            bridged = true;
            sink.Book(entry);
        }
    }

    internal static bool AcceptBinanceLinked(PlayerEvent entry, long last, bool bridged, bool bridgeWithPrevious = false)
    {
        if (bridged && entry.Sequence <= last || !bridged && entry.Sequence < last) return false;
        if (entry.Sequence is not { } end || entry.FirstSequence is not { } start || start > end ||
            entry.PreviousSequence is not { } previous)
            throw Missing(last, entry.PreviousSequence ?? entry.FirstSequence);
        bool matches = bridged ? previous == last : bridgeWithPrevious ? previous <= last : start <= last || previous == last;
        if (!matches) throw Missing(last, previous);
        return true;
    }

    private static async Task BinanceTrades(Market market, PlayerFeedSink sink, CancellationToken ct)
    {
        bool aggregate = market.Contract != null || market.Venue == Venue.Alpha;
        string stream = market.StreamSymbol.ToLowerInvariant() + (aggregate ? "@aggTrade" : "@trade");
        await using var socket = new PlayerSocket(ct);
        await ConnectBinance(socket, market, stream, depth: false);
        sink.ReadyTrades();
        while (true)
        {
            using var json = await socket.Json(100_000);
            Reject(json.RootElement);
            var row = BinanceData(json.RootElement);
            if (row.Optional("e") == "serverShutdown") throw new IOException("Биржа перезапускает поток");
            if (row.Optional("e") != (aggregate ? "aggTrade" : "trade") ||
                !row.Optional("s").Equals(market.StreamSymbol, StringComparison.OrdinalIgnoreCase)) continue;
            sink.Trades([new(Number(row, "p"), Number(row, "q"), Microseconds(row, "T"),
                Flag(row, "m") ? PlayerSide.Sell : PlayerSide.Buy, Id(row, aggregate ? "a" : "t"),
                FirstExecution: Id(row, "f"), LastExecution: Id(row, "l"))]);
        }
    }

    private static string BybitAddress(Market market) =>
        "wss://stream.bybit.com/v5/public/" + (market.Contract?.Product ?? "spot");

    private async Task BybitBook(PlayerMarket source, PlayerFeedSink sink, CancellationToken ct)
    {
        var market = source.Market;
        string topic = "orderbook.full." + market.StreamSymbol;
        await using var socket = new PlayerSocket(ct);
        await socket.Connect(BybitAddress(market));
        await socket.Send(new { op = "subscribe", args = new[] { topic } });
        socket.Ping(() => new { op = "ping" });
        var since = Stopwatch.StartNew();
        // Wait for the exchange to register the subscription before taking the snapshot.
        while (true)
        {
            using var json = await socket.Json(InitialTimeout(since, false));
            var row = json.RootElement;
            Reject(row);
            if (row.Optional("op") == "subscribe" && Flag(row, "success")) break;
        }

        var seed = await api.PlayerSeed(source, socket.Token);
        if (seed.Optional("s") != market.StreamSymbol) throw new IOException("Биржа прислала снимок другого рынка");
        long last = RequiredId(seed, "u"), cross = RequiredId(seed, "seq");
        sink.Book(Book(true, seed, "b", "a", OptionalTime(seed, "cts") ?? OptionalTime(seed, "ts"), last) with
            { CrossSequence = cross });
        bool linked = false;
        while (true)
        {
            using var json = await socket.Json();
            var row = json.RootElement;
            Reject(row);
            if (row.Optional("topic") != topic) continue;
            var data = row.GetProperty("data");
            long next = RequiredId(data, "u"), nextCross = RequiredId(data, "seq");
            if (!AcceptBybit(last, cross, next, nextCross, linked)) continue;
            sink.Book(Book(false, data, "b", "a", OptionalTime(row, "cts") ?? OptionalTime(row, "ts"), next) with
                { CrossSequence = nextCross });
            (last, cross) = (next, nextCross);
            linked = true;
        }
    }

    internal static bool AcceptBybit(long last, long cross, long next, long nextCross, bool linked)
    {
        if (linked && next == 1) throw Missing(last, next);
        if (nextCross < cross) return false;
        if (next == last && nextCross == cross) return false;
        if (next == 1 || next != last + 1 || nextCross <= cross) throw Missing(last, next);
        return true;
    }

    private static async Task BybitTrades(Market market, PlayerFeedSink sink, CancellationToken ct)
    {
        string topic = "publicTrade." + market.StreamSymbol;
        await using var socket = new PlayerSocket(ct);
        await socket.Connect(BybitAddress(market));
        await socket.Send(new { op = "subscribe", args = new[] { topic } });
        socket.Ping(() => new { op = "ping" });
        var since = Stopwatch.StartNew();
        while (true)
        {
            using var json = await socket.Json(InitialTimeout(since, sink.TradesReady));
            var row = json.RootElement;
            Reject(row);
            if (row.Optional("op") == "subscribe" && Flag(row, "success")) sink.ReadyTrades();
            if (row.Optional("topic") == topic)
                sink.Trades(row.GetProperty("data").EnumerateArray().Select(print => Print(print, "p", "v", "T", "S", "i") with
                    { Sequence = MaybeId(print, "seq"), Rpi = Flag(print, "RPI") }));
        }
    }
}
