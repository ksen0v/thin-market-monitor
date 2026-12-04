using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace ThinMarketMonitor;

internal sealed partial class PlayerStreams
{
    private static async Task Okx(PlayerMarket source, PlayerFeedSink sink, bool book, CancellationToken ct)
    {
        string channel = book ? "books-rpi" : "trades-all";
        string symbol = source.Market.StreamSymbol;
        await using var socket = new PlayerSocket(ct);
        await socket.Connect("wss://ws.okx.com/ws/v5/" + (book ? "public" : "business"));
        await socket.Send(new { op = "subscribe", args = new[] { new { channel, instId = symbol } } });
        socket.Ping(() => "ping");
        var since = Stopwatch.StartNew();
        long? last = null;
        while (true)
        {
            using var json = await socket.Json(InitialTimeout(since, book ? last.HasValue : sink.TradesReady));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) continue;
            Reject(root);
            if (!root.TryGetProperty("arg", out var arg) || arg.Optional("channel") != channel || arg.Optional("instId") != symbol)
                continue;
            if (!book && root.Optional("event") == "subscribe") sink.ReadyTrades();
            if (!root.TryGetProperty("data", out var rows)) continue;
            if (!book)
            {
                sink.Trades(rows.EnumerateArray().Select(row => Print(row, "px", "sz", "ts", "side", "tradeId") with
                    { Sequence = MaybeId(row, "seqId") }));
                continue;
            }
            foreach (var row in rows.EnumerateArray())
            {
                bool snapshot = root.Optional("action") == "snapshot";
                long next = RequiredId(row, "seqId");
                long previous = RequiredId(row, "prevSeqId");
                var entry = Book(snapshot, row, "bids", "asks", Microseconds(row, "ts"), next, previous: previous, count: 3);
                if (!snapshot)
                {
                    if (last == null || previous != last || next < previous) throw Missing(last ?? 0, previous);
                    if (next == last && entry.Bids!.Length == 0 && entry.Asks!.Length == 0) continue;
                    if (next == last) throw Missing(last.Value, previous);
                }
                else if (last.HasValue) sink.Gap(PlayerFeed.Book, "Биржа пересоздала стакан");
                sink.Book(entry);
                last = next;
            }
        }
    }

    private static async Task Combined(PlayerMarket source, PlayerFeedSink sink, CancellationToken ct)
    {
        var market = source.Market;
        await using var socket = new PlayerSocket(ct);
        switch (market.Venue)
        {
            case Venue.Gate: await SubscribeGate(socket, market); break;
            case Venue.KuCoin: await SubscribeKuCoin(socket, market); break;
            case Venue.Bitget: await SubscribeBitget(socket, market); break;
            case Venue.Kraken: await SubscribeKraken(socket, source); break;
            case Venue.Hyperliquid: await SubscribeHyperliquid(socket, market); break;
            default: throw new InvalidOperationException("Для этого рынка нет потока записи");
        }
        var state = new PlayerSubscription(source, sink);
        var since = Stopwatch.StartNew();
        while (true)
        {
            using var json = await socket.Json(InitialTimeout(since, state.Ready && sink.TradesReady));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) continue;
            Reject(root);
            switch (market.Venue)
            {
                case Venue.Gate: ReadGate(root, market, state, sink); break;
                case Venue.KuCoin: ReadKuCoin(root, market, state, sink); break;
                case Venue.Bitget: ReadBitget(root, market, state, sink); break;
                case Venue.Kraken: ReadKraken(root, market, state, sink); break;
                case Venue.Hyperliquid: ReadHyperliquid(root, market, state, sink); break;
            }
        }
    }

    private static async Task SubscribeGate(PlayerSocket socket, Market market)
    {
        string prefix = market.Contract == null ? "spot" : "futures";
        string symbol = market.StreamSymbol;
        string address = market.Contract == null ? "wss://api.gateio.ws/ws/v4/" :
            "wss://fx-ws.gateio.ws/v4/ws/" + market.Contract.Product.Split('/')[1];
        await socket.Connect(address);
        object Message(string topic, string[]? payload = null) =>
            new { time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), channel = $"{prefix}.{topic}",
                @event = payload == null ? "" : "subscribe", payload };
        await socket.Send(Message("obu", [$"ob.{symbol}.400"]));
        await socket.Send(Message("trades", [symbol]));
    }

    private static void ReadGate(JsonElement root, Market market, PlayerSubscription state, PlayerFeedSink sink)
    {
        string channel = root.Optional("channel"), action = root.Optional("event"), symbol = market.StreamSymbol;
        if (!root.TryGetProperty("result", out var data)) return;
        switch (channel)
        {
            case "spot.obu": case "futures.obu":
                if (data.ValueKind != JsonValueKind.Object || !data.Optional("s").Equals($"ob.{symbol}.400", StringComparison.Ordinal))
                    return;
                bool snapshot = Flag(data, "full");
                state.Range(Book(snapshot, data, "b", "a", OptionalTime(data, "t"), RequiredId(data, "u"), MaybeId(data, "U"),
                    optionalSides: !snapshot));
                break;
            case "spot.trades": case "futures.trades":
                if (action == "subscribe" && data.ValueKind == JsonValueKind.Object && data.Optional("status") == "success")
                    sink.ReadyTrades();
                if (action != "update") return;
                if (market.Contract == null)
                {
                    if (data.Optional("currency_pair") == symbol)
                        sink.Trades([Print(data, "price", "amount", "create_time_ms", "side", "id")]);
                }
                else sink.Trades(data.EnumerateArray().Where(print => print.Optional("contract") == symbol).Select(print =>
                {
                    decimal size = Number(print, "size");
                    return new PlayerPrint(Number(print, "price"), Math.Abs(size), Microseconds(print, "create_time_ms"),
                        size > 0 ? PlayerSide.Buy : PlayerSide.Sell, Id(print, "id"));
                }));
                break;
        }
    }

    private static async Task SubscribeKuCoin(PlayerSocket socket, Market market)
    {
        bool spot = market.Contract == null;
        string tradeType = spot ? "SPOT" : "FUTURES", symbol = market.StreamSymbol;
        await socket.Connect(spot ? "wss://x-push-spot.kucoin.com" : "wss://x-push-futures.kucoin.com");
        await socket.Send(new { id = "book", action = "SUBSCRIBE", channel = "obu", tradeType, symbol, depth = "increment@10ms" });
        await socket.Send(new { id = "trades", action = "SUBSCRIBE", channel = "trade", tradeType, symbol });
        socket.Ping(() => new { id = Guid.NewGuid().ToString("N"), op = "ping" }, 12);
    }

    private static void ReadKuCoin(JsonElement root, Market market, PlayerSubscription state, PlayerFeedSink sink)
    {
        string channel = root.Optional("T"), symbol = market.StreamSymbol;
        if (root.Optional("id") == "trades" && Flag(root, "result")) sink.ReadyTrades();
        if (!root.TryGetProperty("d", out var data) || data.Optional("s") != symbol) return;
        if (channel is "obu.SPOT" or "obu.FUTURES")
            state.Range(Book(root.Optional("t") == "snapshot", data, "b", "a", RequiredId(data, "M") / 1000,
                RequiredId(data, "C"), RequiredId(data, "O")));
        else if (channel is "trade.SPOT" or "trade.FUTURES")
            sink.Trades([new(Number(data, "p"), Number(data, "q"), RequiredId(data, "M") / 1000,
                Side(data.Optional("S")), Id(data, "ti"))]);
    }

    private static async Task SubscribeBitget(PlayerSocket socket, Market market)
    {
        string instType = market.Contract?.Product.ToLowerInvariant() ?? "spot";
        string symbol = market.StreamSymbol;
        await socket.Connect("wss://ws.bitget.com/v3/ws/public");
        await socket.Send(new { op = "subscribe", args = new[] { "books", "publicTrade" }.Select(topic => new { instType, topic, symbol }) });
        socket.Ping(() => "ping");
    }

    private static void ReadBitget(JsonElement root, Market market, PlayerSubscription state, PlayerFeedSink sink)
    {
        if (!root.TryGetProperty("arg", out var arg) || arg.Optional("symbol") != market.StreamSymbol) return;
        string topic = arg.Optional("topic");
        if (topic is "trade" or "publicTrade" && root.Optional("event") == "subscribe") sink.ReadyTrades();
        if (!root.TryGetProperty("data", out var rows)) return;
        if (topic == "books")
        {
            foreach (var row in rows.EnumerateArray())
                state.Link(Book(root.Optional("action") == "snapshot", row, "b", "a", Microseconds(row, "ts"),
                    RequiredId(row, "seq"), previous: MaybeId(row, "pseq")), firstMayOverlap: true);
        }
        else if (topic is "trade" or "publicTrade")
            sink.Trades(rows.EnumerateArray().Select(row => Print(row, "p", "v", "T", "S", "i") with
                { Rpi = row.Optional("isRPI") == "yes" }));
    }

    private static async Task SubscribeHyperliquid(PlayerSocket socket, Market market)
    {
        await socket.Connect(ExtendedStreams.Address(market));
        foreach (string type in new[] { "l2Book", "trades" })
            await socket.Send(new { method = "subscribe", subscription = new { type, coin = market.StreamSymbol } });
        socket.Ping(() => new { method = "ping" }, 25);
    }

    private static void ReadHyperliquid(JsonElement root, Market market, PlayerSubscription state, PlayerFeedSink sink)
    {
        if (!root.TryGetProperty("data", out var data)) return;
        string symbol = market.StreamSymbol;
        switch (root.Optional("channel"))
        {
            case "subscriptionResponse":
                if (data.TryGetProperty("subscription", out var subscription) && subscription.Optional("type") == "trades")
                    sink.ReadyTrades();
                break;
            case "l2Book" when data.Optional("coin") == symbol:
                var sides = data.GetProperty("levels");
                PlayerLevel[] SideRows(JsonElement list) => list.EnumerateArray().Select(row =>
                    new PlayerLevel(Number(row, "px"), Number(row, "sz"), (int?)MaybeId(row, "n"))).ToArray();
                state.Snapshot(new(PlayerEventKind.BookSnapshot, ExchangeTime: Microseconds(data, "time"),
                    Bids: SideRows(sides[0]), Asks: SideRows(sides[1])), reset: false);
                break;
            case "trades":
                sink.Trades(data.EnumerateArray().Where(row => row.Optional("coin") == symbol)
                    .Select(row => Print(row, "px", "sz", "time", "side", "tid")));
                break;
        }
    }

    private sealed class PlayerSubscription(PlayerMarket source, PlayerFeedSink sink)
    {
        private PlayerBook? checksummed;
        private long? last;
        private bool linked;
        public bool Ready { get; private set; }

        public void Snapshot(PlayerEvent entry, bool reset = true)
        {
            if (Ready && reset) sink.Gap(PlayerFeed.Book, "Биржа пересоздала стакан");
            (Ready, last, linked) = (true, entry.Sequence, false);
            sink.Book(entry);
        }

        public void Range(PlayerEvent entry)
        {
            if (entry.Kind == PlayerEventKind.BookSnapshot) { Snapshot(entry); return; }
            if (last == null) throw new IOException("Получено изменение до снимка стакана");
            if (!ApplyRange(entry, last.Value)) return;
            last = entry.Sequence;
            sink.Book(entry);
        }

        public void Link(PlayerEvent entry, bool firstMayOverlap = false)
        {
            if (entry.Kind == PlayerEventKind.BookSnapshot) { Snapshot(entry); return; }
            if (last == null) throw new IOException("Получено изменение до снимка стакана");
            if (entry.Sequence == last && entry.PreviousSequence == last &&
                entry.Bids!.Length == 0 && entry.Asks!.Length == 0) return;
            if (entry.Sequence == null || entry.Sequence <= last || entry.PreviousSequence == null ||
                (linked || !firstMayOverlap ? entry.PreviousSequence != last : entry.PreviousSequence > last))
                throw Missing(last.Value, entry.PreviousSequence);
            last = entry.Sequence;
            linked = true;
            sink.Book(entry);
        }

        public void KrakenChecksum(PlayerEvent entry, uint checksum)
        {
            checksummed ??= new(source);
            if (!Ready && entry.Kind != PlayerEventKind.BookSnapshot)
                throw new IOException("Получено изменение до снимка стакана");
            checksummed.Apply(entry);
            if (PlayerCrc.Kraken(checksummed) != checksum) throw new IOException("Контрольная сумма стакана Kraken не совпала");
            if (entry.Kind == PlayerEventKind.BookSnapshot) Snapshot(entry);
            else sink.Book(entry);
        }
    }
}

internal static class PlayerCrc
{
    private static readonly uint[] Table = Enumerable.Range(0, 256).Select(index =>
    {
        uint value = (uint)index;
        for (int bit = 0; bit < 8; bit++)
            value = (value & 1) == 1 ? 0xedb88320u ^ (value >> 1) : value >> 1;
        return value;
    }).ToArray();

    public static uint Kraken(PlayerBook book)
    {
        uint crc = uint.MaxValue;
        foreach (var level in book.Best(BookSide.Ask, 10).Concat(book.Best(BookSide.Bid, 10)))
        {
            Add(level.Price);
            Add(level.Size);
        }
        return ~crc;

        void Add(decimal number)
        {
            string value = number.ToString(CultureInfo.InvariantCulture);
            bool significant = false;
            foreach (char digit in value)
            {
                if (digit == '.' || !significant && digit == '0') continue;
                significant = true;
                crc = Table[(crc ^ digit) & 255] ^ (crc >> 8);
            }
        }
    }
}
