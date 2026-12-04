using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace ThinMarketMonitor;

internal sealed partial class PlayerStreams
{
    private static async Task HtxBook(PlayerMarket source, PlayerFeedSink sink, CancellationToken ct)
    {
        var market = source.Market;
        if (market.Contract == null)
        {
            await HtxSpotBook(source, sink, ct);
            return;
        }
        string topic = $"market.{market.StreamSymbol}.depth.size_{source.Depth}.high_freq";
        await using var socket = new PlayerSocket(ct);
        await socket.Connect(ExtendedStreams.Address(market));
        await socket.Send(new { sub = topic, data_type = "incremental", id = "book" });
        var state = new PlayerSubscription(source, sink);
        var since = Stopwatch.StartNew();
        while (true)
        {
            using var json = await socket.Json(InitialTimeout(since, state.Ready), gzip: true);
            var root = json.RootElement;
            if (await HtxHeartbeat(socket, root) || !root.Optional("ch").Equals(topic, StringComparison.OrdinalIgnoreCase)) continue;
            var tick = root.GetProperty("tick");
            long version = RequiredId(tick, "version");
            state.Range(Book(tick.Optional("event") == "snapshot", tick, "bids", "asks", OptionalTime(tick, "ts"),
                version, version, optionalSides: true));
        }
    }

    private static async Task HtxSpotBook(PlayerMarket source, PlayerFeedSink sink, CancellationToken ct)
    {
        string topic = $"market.{source.Market.StreamSymbol}.mbp.{source.Depth}";
        await using var socket = new PlayerSocket(ct);
        await socket.Connect("wss://api.huobi.pro/feed");
        await socket.Send(new { sub = topic, id = "book" });
        // The image can lag the incremental feed. Buffer updates first, and bridge the exact version range.
        await Task.Delay(1000, socket.Token);
        await socket.Send(new { req = topic, id = "seed" });
        var state = new PlayerSubscription(source, sink);
        var since = Stopwatch.StartNew();
        var buffered = new Queue<PlayerEvent>();
        long seedVersion = -1;
        while (true)
        {
            using var json = await socket.Json(InitialTimeout(since, state.Ready), gzip: true);
            var root = json.RootElement;
            if (await HtxHeartbeat(socket, root)) continue;
            if (root.Optional("rep") == topic)
            {
                var seed = root.GetProperty("data");
                seedVersion = RequiredId(seed, "seqNum");
                while (buffered.TryPeek(out var old) && old.Sequence <= seedVersion) buffered.Dequeue();
                if (buffered.TryPeek(out var first) && first.PreviousSequence > seedVersion)
                {
                    await Task.Delay(350, socket.Token);
                    await socket.Send(new { req = topic, id = "seed" });
                    continue;
                }
                state.Snapshot(Book(true, seed, "bids", "asks", OptionalTime(root, "ts"), seedVersion));
                while (buffered.TryDequeue(out var delta)) state.Link(delta, firstMayOverlap: true);
            }
            else if (root.Optional("ch") == topic)
            {
                var tick = root.GetProperty("tick");
                var delta = Book(false, tick, "bids", "asks", OptionalTime(root, "ts"), RequiredId(tick, "seqNum"),
                    previous: RequiredId(tick, "prevSeqNum"), optionalSides: true);
                if (!state.Ready)
                {
                    if (buffered.Count == 256) throw new IOException("Снимок HTX не удалось согласовать с изменениями");
                    buffered.Enqueue(delta);
                }
                else if (delta.Sequence > seedVersion) state.Link(delta, firstMayOverlap: true);
            }
        }
    }

    private static async Task HtxTrades(Market market, PlayerFeedSink sink, CancellationToken ct)
    {
        string topic = $"market.{market.StreamSymbol}.trade.detail";
        await using var socket = new PlayerSocket(ct);
        await socket.Connect(ExtendedStreams.Address(market));
        await socket.Send(new { sub = topic, id = "trades" });
        var since = Stopwatch.StartNew();
        while (true)
        {
            using var json = await socket.Json(InitialTimeout(since, sink.TradesReady), gzip: true);
            var root = json.RootElement;
            if (await HtxHeartbeat(socket, root)) continue;
            if (root.Optional("subbed").Equals(topic, StringComparison.OrdinalIgnoreCase)) sink.ReadyTrades();
            if (root.Optional("ch").Equals(topic, StringComparison.OrdinalIgnoreCase))
                sink.Trades(root.GetProperty("tick").GetProperty("data").EnumerateArray().Select(row =>
                    Print(row, "price", "amount", "ts", "direction", "tradeId") with { Id = Id(row, "tradeId") ?? Id(row, "id") }));
        }
    }

    private static async Task<bool> HtxHeartbeat(PlayerSocket socket, JsonElement root)
    {
        Reject(root);
        if (root.Optional("status") == "error") throw new IOException(root.Optional("err-msg"));
        if (!root.TryGetProperty("ping", out var ping)) return false;
        await socket.Send(new { pong = ping });
        return true;
    }
}
