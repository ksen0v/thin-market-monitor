using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace ThinMarketMonitor;

internal sealed partial class PlayerStreams(ExchangeApi api)
{
    public static PlayerMarket? Describe(Market market)
    {
        if (!market.Streaming) return null;
        bool spot = market.Contract == null;
        return market.Venue switch
        {
            Venue.Binance when spot => new(market, 5000, PlayerBookMode.SeededDepth,
                "L2 • стартовый снимок до 5 000 уровней с каждой стороны", market.Base, "Отдельные сделки"),
            Venue.Binance => new(market, 1000, PlayerBookMode.SeededDepth,
                "L2 • стартовый снимок до 1 000 уровней с каждой стороны", market.Contract?.Product == "coinm" ? "контр." : market.Base,
                "Агрегированные сделки Binance"),
            Venue.Alpha => new(market, 1000, PlayerBookMode.SeededDepth,
                "L2 • UI и API, стартовый снимок до 1 000 уровней с каждой стороны", market.Base, "Агрегированные сделки Binance Alpha"),
            Venue.Aster => new(market, 1000, PlayerBookMode.SeededDepth, "L2 • стартовый снимок до 1 000 уровней с каждой стороны",
                market.Base, spot ? "Отдельные сделки" : "Агрегированные сделки Aster"),
            Venue.BitMart => new(market, spot ? 100 : 50, PlayerBookMode.SeededDepth,
                spot ? "L2 • стартовый снимок до 100 уровней с каждой стороны" : "L2 • стартовый снимок до 50 уровней с каждой стороны",
                spot ? market.Base : "контр.", "Публичные сделки BitMart"),
            Venue.Bybit => new(market, 10000, PlayerBookMode.SeededDepth,
                "L2 • глубокий публичный стакан Bybit, без RPI",
                market.Contract?.Product == "inverse" ? "контр." : market.Base, "Отдельные сделки"),
            Venue.Okx => new(market, 400, PlayerBookMode.TopLevels, "L2 • до 400 уровней с RPI", spot ? market.Base : "контр.",
                "Отдельные сделки"),
            Venue.Gate => new(market, 400, PlayerBookMode.TopLevels, "L2 • до 400 уровней", spot ? market.Base : "контр.",
                "Публичные сделки"),
            Venue.KuCoin => new(market, 500, PlayerBookMode.TopLevels, "L2 • до 500 уровней", spot ? market.Base : "контр.",
                "Отдельные сделки"),
            Venue.Bitget => new(market, 1000, PlayerBookMode.TopLevels, "L2 • глубина инструмента до 1 000 уровней",
                spot ? market.Base : "бирж. ед.", "Отдельные сделки"),
            Venue.Mexc => new(market, spot ? 2000 : 1500, PlayerBookMode.SeededDepth,
                spot ? "L2 • стартовый снимок до 2 000 уровней с каждой стороны"
                    : "L2 • стартовый снимок до 1 500 уровней с каждой стороны",
                spot ? market.Base : "контр.", spot ? "Публичные сделки MEXC (пакеты)" : "Публичные сделки MEXC"),
            Venue.Weex => new(market, 200, PlayerBookMode.TopLevels, "L2 • до 200 уровней", market.Base, "Отдельные сделки"),
            Venue.Htx => new(market, spot ? 400 : 150, PlayerBookMode.TopLevels, spot ? "L2 • до 400 уровней" : "L2 • до 150 уровней",
                spot ? market.Base : "контр.", "Публичные сделки HTX"),
            Venue.Kraken when spot => new(market, 1000, PlayerBookMode.TopLevels,
                "L2 • до 1 000 уровней, контрольная сумма верхних 10", market.Base, "Отдельные сделки"),
            Venue.Kraken => new(market, 0, PlayerBookMode.FullDepth, "L2 • публичная глубина фьючерсов",
                market.Contract?.Unit == QuantityUnit.Quote ? "контр." : market.Base, "Отдельные сделки"),
            Venue.Hyperliquid => new(market, 20, PlayerBookMode.RepeatedSnapshots, "L2 • снимки до 20 уровней", market.Base,
                "Отдельные сделки"),
            Venue.Lighter => new(market, 0, PlayerBookMode.FullDepth,
                "L2 • публичная глубина + наблюдения отдельных заявок", market.Base, "Сделки с ID заявок", true),
            _ => null
        };
    }

    public Task Record(PlayerMarket source, Action<PlayerEvent> emit, CancellationToken ct)
    {
        var sink = new PlayerFeedSink(emit);
        return source.Market.Venue switch
        {
            Venue.Binance or Venue.Alpha or Venue.Aster => Task.WhenAll(
                Retry(() => BinanceBook(source, sink, ct), sink, PlayerFeed.Book, ct),
                Retry(() => BinanceTrades(source.Market, sink, ct), sink, PlayerFeed.Trades, ct)),
            Venue.Okx => Task.WhenAll(
                Retry(() => Okx(source, sink, true, ct), sink, PlayerFeed.Book, ct),
                Retry(() => Okx(source, sink, false, ct), sink, PlayerFeed.Trades, ct)),
            Venue.Bybit => Task.WhenAll(
                Retry(() => BybitBook(source, sink, ct), sink, PlayerFeed.Book, ct),
                Retry(() => BybitTrades(source.Market, sink, ct), sink, PlayerFeed.Trades, ct)),
            Venue.Lighter => Task.WhenAll(
                Retry(() => Lighter(source, sink, ct), sink, null, ct),
                Retry(() => LighterOrders(source.Market, sink, ct), sink, PlayerFeed.Orders, ct)),
            Venue.Mexc => Retry(() => Mexc(source, sink, ct), sink, null, ct),
            Venue.Weex => Retry(() => Weex(source, sink, ct), sink, null, ct),
            Venue.BitMart => Retry(() => BitMart(source, sink, ct), sink, null, ct),
            Venue.Htx => Task.WhenAll(
                Retry(() => HtxBook(source, sink, ct), sink, PlayerFeed.Book, ct),
                Retry(() => HtxTrades(source.Market, sink, ct), sink, PlayerFeed.Trades, ct)),
            _ => Retry(() => Combined(source, sink, ct), sink, null, ct)
        };
    }

    private static async Task Retry(Func<Task> connect, PlayerFeedSink sink, PlayerFeed? feed, CancellationToken ct)
    {
        int delay = 2;
        while (!ct.IsCancellationRequested)
        {
            var elapsed = Stopwatch.StartNew();
            try
            {
                await connect();
                if (!ct.IsCancellationRequested) throw new IOException("Биржа закрыла поток");
            }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or WebSocketException or HttpRequestException or
                OperationCanceledException or JsonException or KeyNotFoundException or FormatException or InvalidOperationException
                or OverflowException or DensityRateLimit)
            {
                sink.Gap(feed, ExchangeApi.ConnectionProblem(ex) ?? ex.Message);
                if (elapsed.Elapsed >= TimeSpan.FromMinutes(1)) delay = 2;
                var wait = ex is DensityRateLimit limited ? limited.Delay :
                    ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or (HttpStatusCode)418 }
                        ? TimeSpan.FromMinutes(2) : TimeSpan.FromMilliseconds(delay * 1000 + Random.Shared.Next(250, 750));
                await Task.Delay(wait, ct);
                delay = Math.Min(45, delay * 2);
            }
        }
    }

    private static int InitialTimeout(Stopwatch since, bool ready)
    {
        if (ready) return 50_000;
        long remaining = 20_000 - since.ElapsedMilliseconds;
        if (remaining <= 0) throw new IOException("Биржа не подтвердила подписку или не прислала снимок");
        return (int)remaining;
    }

    private static PlayerLevel[] Levels(JsonElement rows, string? price = null, string? size = null, int? count = null)
    {
        var levels = new PlayerLevel[rows.GetArrayLength()];
        int i = 0;
        foreach (var row in rows.EnumerateArray())
        {
            var px = Number(price == null ? row[0] : row.GetProperty(price));
            var qty = Number(size == null ? row[1] : row.GetProperty(size));
            int? orders = count is { } index && row.GetArrayLength() > index ? (int?)Number(row[index]) : null;
            if (px <= 0 || qty < 0 || orders < 0) throw new JsonException("Недействительный уровень стакана");
            levels[i++] = new(px, qty, orders);
        }
        return levels;
    }

    private static PlayerEvent Book(bool snapshot, JsonElement row, string bid, string ask, long? time = null,
        long? sequence = null, long? first = null, long? previous = null, int? count = null, bool optionalSides = false)
    {
        return new(snapshot ? PlayerEventKind.BookSnapshot : PlayerEventKind.BookDelta,
            ExchangeTime: time, Sequence: sequence, FirstSequence: first, PreviousSequence: previous,
            Bids: ReadSide(bid), Asks: ReadSide(ask));

        PlayerLevel[] ReadSide(string side) => optionalSides && !row.TryGetProperty(side, out _) ? [] :
            Levels(row.GetProperty(side), count: count);
    }

    private static decimal Number(JsonElement element) => element.ValueKind == JsonValueKind.Number ? element.GetDecimal() :
        decimal.Parse(element.GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static decimal Number(JsonElement row, string name) => Number(row.GetProperty(name));
    private static long RequiredId(JsonElement row, string name) => MaybeId(row, name) ??
        throw new JsonException("Биржа не прислала номер обновления");
    private static long? MaybeId(JsonElement row, string name) =>
        long.TryParse(row.Optional(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) ? value : null;
    private static long Microseconds(JsonElement row, string milliseconds) =>
        checked((long)(Number(row, milliseconds) * 1000));
    private static long? OptionalTime(JsonElement row, string milliseconds) =>
        row.TryGetProperty(milliseconds, out var value) && value.ValueKind != JsonValueKind.Null ? (long)(Number(value) * 1000) : null;
    private static long IsoTime(JsonElement row, string name) => (DateTimeOffset.Parse(row.Str(name), CultureInfo.InvariantCulture)
        .UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;

    private static PlayerSide Side(string value) => value.ToLowerInvariant() switch
    {
        "buy" or "b" => PlayerSide.Buy, "sell" or "a" or "s" => PlayerSide.Sell, _ => PlayerSide.Unknown
    };

    private static string? Id(JsonElement row, string field) => row.Optional(field) is { Length: > 0 } id ? id : null;

    private static PlayerPrint Print(JsonElement row, string price, string quantity, string timestamp, string side, string id) =>
        new(Number(row, price), Number(row, quantity), Microseconds(row, timestamp), Side(row.Optional(side)), Id(row, id));

    internal static bool ApplyRange(PlayerEvent entry, long last)
    {
        if (entry.Sequence <= last) return false;
        if (entry.FirstSequence is not { } start || entry.Sequence is not { } end || start > end || start > last + 1)
            throw Missing(last, entry.FirstSequence);
        return true;
    }

    private static IOException Missing(long last, long? next) =>
        new($"Пропуск в стакане после обновления {last} ({next?.ToString() ?? "номер не получен"})");

    private static bool Flag(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    private static void Reject(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        if (root.Optional("event") == "error" || root.Optional("type") == "error" ||
            root.Optional("success") == "False" || root.Optional("result") == "False" ||
            root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
        {
            string detail = string.Join(" ", new[] { root.Optional("msg"), root.Optional("ret_msg"), root.Optional("message"),
                root.Optional("err-msg"), root.Optional("error") }.Where(s => s.Length > 0));
            throw new IOException(detail.Length == 0 ? "Биржа отклонила подписку" : detail);
        }
    }
}

internal sealed class PlayerFeedSink(Action<PlayerEvent> emit)
{
    private const int RecentIds = 8192;
    private readonly HashSet<string> ids = new(StringComparer.Ordinal);
    private readonly Queue<string> idOrder = new(RecentIds);
    private bool tradesReady;
    public bool TradesReady => tradesReady;

    public void Book(PlayerEvent entry) => emit(entry);
    public void Orders(PlayerOrder[] orders) => emit(new(PlayerEventKind.OrderSnapshot, Orders: orders));

    public void ReadyTrades()
    {
        if (tradesReady) return;
        tradesReady = true;
        emit(new(PlayerEventKind.TradeReady));
    }

    public void Trades(IEnumerable<PlayerPrint> batch)
    {
        ReadyTrades();
        var prints = new List<PlayerPrint>();
        foreach (var print in batch)
        {
            if (print.Price <= 0 || print.Size <= 0 || print.ExchangeTime <= 0)
                throw new JsonException("Недействительная сделка");
            if (print.Id is { Length: > 0 } id)
            {
                if (!ids.Add(id)) continue;
                idOrder.Enqueue(id);
                if (idOrder.Count > RecentIds) ids.Remove(idOrder.Dequeue());
            }
            prints.Add(print);
        }
        if (prints.Count != 0) emit(new(PlayerEventKind.Prints, Prints: prints.ToArray()));
    }

    public void Gap(PlayerFeed? feed, string reason)
    {
        if (feed is null or PlayerFeed.Book) emit(new(PlayerEventKind.BookGap, Note: reason));
        if (feed is null or PlayerFeed.Trades)
        {
            tradesReady = false;
            emit(new(PlayerEventKind.TradeGap, Note: reason));
        }
        if (feed == PlayerFeed.Orders) emit(new(PlayerEventKind.OrderGap, Note: reason));
    }
}

internal sealed class PlayerSocket : IAsyncDisposable
{
    private readonly ClientWebSocket socket = ExtendedStreams.Socket();
    private readonly CancellationTokenSource life;
    private readonly byte[] buffer = new byte[16384];
    private readonly MemoryStream payload = new(16384);
    private Task? heartbeat;

    public PlayerSocket(CancellationToken ct) => life = CancellationTokenSource.CreateLinkedTokenSource(ct);
    public CancellationToken Token => life.Token;
    public ReadOnlyMemory<byte> Payload => payload.GetBuffer().AsMemory(0, (int)payload.Length);
    public Task Connect(string uri) => ExtendedStreams.Connect(socket, new(uri), Token);
    public Task Connect(Uri uri) => ExtendedStreams.Connect(socket, uri, Token);
    public Task Send(object message) => message is string raw
        ? socket.SendAsync(Encoding.UTF8.GetBytes(raw).AsMemory(), WebSocketMessageType.Text, true, Token).AsTask()
        : ExtendedStreams.Send(socket, message, Token);
    public Task<WebSocketMessageType> Read(int timeout = 50_000) =>
        ExtendedStreams.ReadMessage(socket, buffer, payload, Token, TimeSpan.FromMilliseconds(timeout));

    public async Task<JsonDocument> Json(int timeout = 50_000, bool gzip = false, bool deflate = false)
    {
        if (gzip) return await ExtendedStreams.Read(socket, buffer, payload, true, Token, TimeSpan.FromMilliseconds(timeout));
        var type = await Read(timeout);
        if (deflate && type == WebSocketMessageType.Binary)
        {
            payload.Position = 0;
            using var unzip = new DeflateStream(payload, CompressionMode.Decompress, leaveOpen: true);
            using var plain = new MemoryStream();
            int size;
            while ((size = unzip.Read(buffer)) != 0)
            {
                if (plain.Length + size > 2_000_000) throw new IOException("Слишком большое сообщение BitMart");
                plain.Write(buffer, 0, size);
            }
            return JsonDocument.Parse(plain.GetBuffer().AsMemory(0, (int)plain.Length));
        }
        return Payload.Span.SequenceEqual("pong"u8) ? JsonDocument.Parse("\"pong\"") : JsonDocument.Parse(Payload);
    }

    public void Ping(Func<object> message, int interval = 15) => heartbeat = SendHeartbeats(message, interval);

    private async Task SendHeartbeats(Func<object> message, int interval)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(interval));
            while (await timer.WaitForNextTickAsync(Token)) await Send(message());
        }
        catch (Exception) when (life.IsCancellationRequested) { }
        catch (WebSocketException) { socket.Abort(); }
    }

    public async ValueTask DisposeAsync()
    {
        await life.CancelAsync();
        socket.Abort();
        if (heartbeat != null) await heartbeat;
        socket.Dispose();
        payload.Dispose();
        life.Dispose();
    }
}
