using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace ThinMarketMonitor;

internal sealed partial class PlayerStreams
{
    private static async Task SubscribeKraken(PlayerSocket socket, PlayerMarket source)
    {
        var market = source.Market;
        string[] symbol = [market.StreamSymbol];
        if (market.Contract == null)
        {
            await socket.Connect(ExtendedStreams.Address(market));
            await socket.Send(new { method = "subscribe", @params = new { channel = "book", symbol, depth = source.Depth } });
            await socket.Send(new { method = "subscribe", @params = new { channel = "trade", symbol, snapshot = false } });
            socket.Ping(() => new { method = "ping" }, 25);
        }
        else
        {
            await socket.Connect("wss://futures.kraken.com/ws/v1");
            foreach (string feed in new[] { "book", "trade", "heartbeat" })
                await socket.Send(new { @event = "subscribe", feed, product_ids = symbol });
        }
    }

    private static void ReadKraken(JsonElement root, Market market, PlayerSubscription state, PlayerFeedSink sink)
    {
        string symbol = market.StreamSymbol;
        if (market.Contract != null)
        {
            string feed = root.Optional("feed");
            if (root.Optional("event") == "alert") throw new IOException(root.Optional("message"));
            if (feed == "trade" && root.Optional("event") == "subscribed") sink.ReadyTrades();
            if (root.Optional("product_id") != symbol) return;
            switch (feed)
            {
                case "book_snapshot":
                    state.Snapshot(new(PlayerEventKind.BookSnapshot, Sequence: RequiredId(root, "seq"),
                        ExchangeTime: Microseconds(root, "timestamp"),
                        Bids: Levels(root.GetProperty("bids"), "price", "qty"), Asks: Levels(root.GetProperty("asks"), "price", "qty")));
                    break;
                case "book":
                    long seq = RequiredId(root, "seq");
                    var level = new PlayerLevel(Number(root, "price"), Number(root, "qty"));
                    var side = Side(root.Optional("side"));
                    if (side == PlayerSide.Unknown || level.Price <= 0 || level.Size < 0)
                        throw new JsonException("Недействительный уровень стакана Kraken");
                    state.Range(new(PlayerEventKind.BookDelta, ExchangeTime: Microseconds(root, "timestamp"),
                        Sequence: seq, FirstSequence: seq,
                        Bids: side == PlayerSide.Buy ? [level] : [], Asks: side == PlayerSide.Sell ? [level] : []));
                    break;
                case "trade":
                    sink.Trades([Print(root, "price", "qty", "time", "side", "uid") with { Sequence = MaybeId(root, "seq"),
                        Liquidation = root.Optional("type") == "liquidation" }]);
                    break;
            }
            return;
        }
        if (root.Optional("method") == "subscribe" && root.TryGetProperty("result", out var result) &&
            result.Optional("channel") == "trade") sink.ReadyTrades();
        if (!root.TryGetProperty("data", out var rows)) return;
        string channel = root.Optional("channel");
        if (channel == "book")
        {
            bool snapshot = root.Optional("type") == "snapshot";
            foreach (var row in rows.EnumerateArray().Where(row => row.Optional("symbol") == symbol))
                state.KrakenChecksum(new(snapshot ? PlayerEventKind.BookSnapshot : PlayerEventKind.BookDelta,
                    ExchangeTime: row.TryGetProperty("timestamp", out _) ? IsoTime(row, "timestamp") : null,
                    Bids: Levels(row.GetProperty("bids"), "price", "qty"), Asks: Levels(row.GetProperty("asks"), "price", "qty")),
                    checked((uint)RequiredId(row, "checksum")));
        }
        else if (channel == "trade" && root.Optional("type") == "update")
            sink.Trades(rows.EnumerateArray().Where(row => row.Optional("symbol") == symbol).Select(row =>
                new PlayerPrint(Number(row, "price"), Number(row, "qty"), IsoTime(row, "timestamp"),
                    Side(row.Optional("side")), Id(row, "trade_id"))));
    }

    private static async Task Lighter(PlayerMarket source, PlayerFeedSink sink, CancellationToken ct)
    {
        var market = source.Market;
        string symbol = market.StreamSymbol;
        await using var socket = new PlayerSocket(ct);
        await socket.Connect(ExtendedStreams.Address(market));
        await socket.Send(new { type = "subscribe", channel = $"order_book/{symbol}" });
        await socket.Send(new { type = "subscribe", channel = $"trade/{symbol}" });
        var state = new PlayerSubscription(source, sink);
        var since = Stopwatch.StartNew();
        while (true)
        {
            using var json = await socket.Json(InitialTimeout(since, state.Ready && sink.TradesReady));
            var root = json.RootElement;
            Reject(root);
            string type = root.Optional("type"), channel = root.Optional("channel");
            if (type == "ping") { await socket.Send(new { type = "pong" }); continue; }
            if (channel == $"order_book:{symbol}" && type is "subscribed/order_book" or "update/order_book")
            {
                var book = root.GetProperty("order_book");
                if (book.Optional("code") is not ("" or "0" or "200")) throw new IOException("Lighter не вернул стакан");
                var entry = new PlayerEvent(type == "subscribed/order_book" ? PlayerEventKind.BookSnapshot : PlayerEventKind.BookDelta,
                    Sequence: RequiredId(book, "nonce"), PreviousSequence: MaybeId(book, "begin_nonce"),
                    ExchangeTime: MaybeId(root, "last_updated_at"),
                    Bids: Levels(book.GetProperty("bids"), "price", "size"), Asks: Levels(book.GetProperty("asks"), "price", "size"));
                state.Link(entry);
            }
            else if (channel == $"trade:{symbol}" && type == "subscribed/trade") sink.ReadyTrades();
            else if (channel == $"trade:{symbol}" && type == "update/trade")
                sink.Trades(LighterPrints(root, symbol).OrderBy(row => row.ExchangeTime));
        }
    }

    private static IEnumerable<PlayerPrint> LighterPrints(JsonElement root, string symbol)
    {
        foreach (string key in new[] { "trades", "liquidation_trades" })
            if (root.TryGetProperty(key, out var rows))
                foreach (var row in rows.EnumerateArray().Where(row => row.Optional("market_id") == symbol))
                    yield return new(Number(row, "price"), Number(row, "size"),
                        MaybeId(row, "transaction_time") is > 0 and var time ? time : Microseconds(row, "timestamp"),
                        Flag(row, "is_maker_ask") ? PlayerSide.Buy : PlayerSide.Sell, Id(row, "trade_id"),
                        BidOrder: Id(row, "bid_id"), AskOrder: Id(row, "ask_id"),
                        Liquidation: key == "liquidation_trades" || row.Optional("type") == "liquidation");
    }

    internal const int LighterOrderLimit = 100;

    private async Task LighterOrders(Market market, PlayerFeedSink sink, CancellationToken ct)
    {
        while (true)
        {
            var book = await api.PlayerOrderSnapshot(market, LighterOrderLimit, ct);
            if (book.Optional("code") != "200") throw new IOException("Lighter не вернул снимок отдельных заявок");
            var bids = Orders(book.GetProperty("bids"), BookSide.Bid);
            var asks = Orders(book.GetProperty("asks"), BookSide.Ask);
            sink.Orders(bids.Concat(asks).ToArray());
            await Task.Delay(TimeSpan.FromSeconds(15), ct);
        }

        static IEnumerable<PlayerOrder> Orders(JsonElement side, BookSide direction)
        {
            foreach (var row in side.EnumerateArray())
            {
                string? id = Id(row, "order_id") ?? Id(row, "order_index");
                decimal price = Number(row, "price"), size = Number(row, "remaining_base_amount");
                if (id == null || price <= 0 || size <= 0) throw new JsonException("Недействительная заявка Lighter");
                yield return new(id, direction, price, size);
            }
        }
    }
}
