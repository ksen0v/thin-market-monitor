using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using WireReader = ThinMarketMonitor.MexcTrades.WireReader;

namespace ThinMarketMonitor;

internal sealed partial class PlayerStreams
{
    private async Task Mexc(PlayerMarket source, PlayerFeedSink sink, CancellationToken ct)
    {
        var market = source.Market;
        bool spot = market.Contract == null;
        string symbol = market.StreamSymbol;
        await using var socket = new PlayerSocket(ct);
        await socket.Connect(spot ? "wss://wbs-api.mexc.com/ws" : "wss://contract.mexc.com/edge");
        string bookTopic = $"spot@public.aggre.depth.v3.api.pb@100ms@{symbol}";
        string tradesTopic = $"spot@public.aggre.deals.v3.api.pb@100ms@{symbol}";
        if (spot)
            await socket.Send(new { method = "SUBSCRIPTION", @params = new[] { bookTopic, tradesTopic } });
        else
        {
            await socket.Send(new { method = "sub.depth", param = new { symbol, compress = false } });
            await socket.Send(new { method = "sub.deal", param = new { symbol } });
        }
        socket.Ping(() => new { method = spot ? "PING" : "ping" });
        var since = Stopwatch.StartNew();
        var state = new PlayerSubscription(source, sink);
        while (true)
        {
            var message = await socket.Read(InitialTimeout(since, state.Ready && sink.TradesReady));
            if (spot && message == WebSocketMessageType.Binary)
            {
                var (book, trades) = DecodeMexc(socket.Payload.Span, symbol);
                if (trades != null) sink.Trades(trades);
                if (book != null)
                {
                    if (!state.Ready) await Seed();
                    state.Range(book);
                }
                continue;
            }
            using var json = JsonDocument.Parse(socket.Payload);
            var root = json.RootElement;
            Reject(root);
            if (spot)
            {
                if (root.Optional("code") is { Length: > 0 } code && code != "0")
                    throw new IOException(root.Optional("msg"));
                string ack = root.Optional("msg");
                if (ack.Contains(tradesTopic, StringComparison.Ordinal)) sink.ReadyTrades();
                if (!state.Ready && ack.Contains(bookTopic, StringComparison.Ordinal)) await Seed();
                continue;
            }
            if (root.Optional("channel") == "rs.sub.depth" && root.Optional("data") == "success" && !state.Ready)
            { await Seed(); continue; }
            if (root.Optional("channel") == "rs.sub.deal" && root.Optional("data") == "success")
            { sink.ReadyTrades(); continue; }
            if (root.Optional("symbol") != symbol) continue;
            if (root.Optional("channel") == "push.depth")
            {
                var update = root.GetProperty("data");
                long version = RequiredId(update, "version");
                if (!state.Ready) await Seed();
                state.Range(Book(false, update, "bids", "asks", OptionalTime(update, "cts") ?? OptionalTime(root, "ts"),
                    version, version, count: 2, optionalSides: true));
            }
            else if (root.Optional("channel") == "push.deal")
                sink.Trades(root.GetProperty("data").EnumerateArray().Select(row =>
                    new PlayerPrint(Number(row, "p"), Number(row, "v"), Microseconds(row, "t"),
                        MexcSide(MaybeId(row, "T")), Id(row, "i"))));
        }

        async Task Seed()
        {
            if (spot) await Task.Delay(350, socket.Token);
            var snapshot = await api.PlayerSeed(source, socket.Token);
            state.Snapshot(Book(true, snapshot, "bids", "asks", OptionalTime(snapshot, "cts") ?? OptionalTime(snapshot, "timestamp"),
                RequiredId(snapshot, spot ? "lastUpdateId" : "version"), count: spot ? null : 2));
        }
    }

    private static PlayerSide MexcSide(long? value) => value switch
    {
        1 => PlayerSide.Buy, 2 => PlayerSide.Sell, _ => PlayerSide.Unknown
    };

    private static (PlayerEvent? Book, PlayerPrint[]? Trades) DecodeMexc(ReadOnlySpan<byte> payload, string symbol)
    {
        ReadOnlySpan<byte> body = default;
        bool rightSymbol = false, depth = false;
        long? sent = null;
        var wrapper = new WireReader(payload);
        while (wrapper.Next(out int field, out var value, out ulong integer))
            switch (field)
            {
                case 3: rightSymbol = Encoding.UTF8.GetString(value) == symbol; break;
                case 6: sent = checked((long)integer * 1000); break;
                case 313: body = value; depth = true; break;
                case 314: body = value; break;
            }
        if (!rightSymbol || body.IsEmpty) return (null, null);
        var batch = new WireReader(body);
        if (depth)
        {
            List<PlayerLevel> bids = [], asks = [];
            long? from = null, to = null;
            while (batch.Next(out int field, out var value, out _))
                switch (field)
                {
                    case 1: asks.Add(MexcLevel(value)); break;
                    case 2: bids.Add(MexcLevel(value)); break;
                    case 4: from = long.Parse(value, CultureInfo.InvariantCulture); break;
                    case 5: to = long.Parse(value, CultureInfo.InvariantCulture); break;
                }
            if (from == null || to == null) throw new JsonException("MEXC не прислал версию стакана");
            return (new(PlayerEventKind.BookDelta, ExchangeTime: sent, FirstSequence: from, Sequence: to,
                Bids: bids.ToArray(), Asks: asks.ToArray()), null);
        }

        List<PlayerPrint> trades = [];
        while (batch.Next(out int field, out var value, out _))
        {
            if (field != 1) continue;
            var row = new WireReader(value);
            decimal price = 0, size = 0;
            long time = 0;
            string? id = null;
            PlayerSide side = PlayerSide.Unknown;
            while (row.Next(out int key, out var item, out ulong integer))
                switch (key)
                {
                    case 1: price = decimal.Parse(item, NumberStyles.Float, CultureInfo.InvariantCulture); break;
                    case 2: size = decimal.Parse(item, NumberStyles.Float, CultureInfo.InvariantCulture); break;
                    case 3: side = MexcSide(checked((long)integer)); break;
                    case 4: time = checked((long)integer * 1000); break;
                    case 5: id = Encoding.UTF8.GetString(item); break;
                }
            trades.Add(new(price, size, time, side, id));
        }
        return (null, trades.ToArray());
    }

    private static PlayerLevel MexcLevel(ReadOnlySpan<byte> payload)
    {
        var row = new WireReader(payload);
        decimal price = 0, size = -1;
        while (row.Next(out int field, out var value, out _))
        {
            if (field == 1) price = decimal.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (field == 2) size = decimal.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        if (price <= 0 || size < 0) throw new JsonException("Недействительный уровень стакана MEXC");
        return new(price, size);
    }

    private static async Task Weex(PlayerMarket source, PlayerFeedSink sink, CancellationToken ct)
    {
        var market = source.Market;
        string symbol = market.StreamSymbol;
        await using var socket = new PlayerSocket(ct);
        await socket.Connect(ExtendedStreams.Address(market));
        await socket.Send(new { method = "SUBSCRIBE", @params = new[] { $"{symbol}@depth200", $"{symbol}@trade" }, id = 1 });
        var state = new PlayerSubscription(source, sink);
        var since = Stopwatch.StartNew();
        while (true)
        {
            using var json = await socket.Json(InitialTimeout(since, state.Ready && sink.TradesReady));
            var root = json.RootElement;
            Reject(root);
            if (root.Optional("event") == "ping")
            { await socket.Send(new { method = "PONG", id = 0 }); continue; }
            if (root.TryGetProperty("ping", out var ping)) { await socket.Send(new { pong = ping }); continue; }
            if (root.Optional("id") == "1" && Flag(root, "result")) sink.ReadyTrades();
            if (root.Optional("s") != symbol) continue;
            switch (root.Optional("e"))
            {
                case "depthSnapshot": case "depth":
                    state.Range(Book(root.Optional("d") == "SNAPSHOT", root, "b", "a", Microseconds(root, "E"),
                        RequiredId(root, "u"), RequiredId(root, "U"), optionalSides: true));
                    break;
                case "trade":
                    sink.Trades(root.GetProperty("d").EnumerateArray().Select(row =>
                        new PlayerPrint(Number(row, "p"), Number(row, "q"), Microseconds(row, "T"),
                            Flag(row, "m") ? PlayerSide.Sell : PlayerSide.Buy, Id(row, "t"))));
                    break;
            }
        }
    }
}
