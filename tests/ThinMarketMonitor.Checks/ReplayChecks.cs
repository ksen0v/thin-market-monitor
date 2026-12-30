using System.Net;
using System.Net.Http;
using System.Text.Json;
using ThinMarketMonitor;

internal static partial class ReplayChecks
{
    private static readonly Market Spot = new(Venue.Binance, "BTCUSDT", "BTC", "USDT");
    private static readonly Market Linear = Spot with { Contract = new("usdm", Streaming: false) };
    private static readonly Market Inverse = new(Venue.Binance, "BTCUSD_PERP", "BTC", "USD",
        new("coinm", 100, QuantityUnit.Quote, Streaming: false));
    private const long Open = 1795291380000;

    private static void Check(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
    }

    public static async Task<int> Live()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var api = new ExchangeApi(http);
        int errors = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var catalog = await api.LoadCatalog(new MarketSource(Venue.Binance, Segment.Futures), stop.Token);
        foreach (var market in new[] { Spot, catalog.Markets.Single(m => m.Key == Linear.Key),
            catalog.Markets.Single(m => m.Key == Inverse.Key) })
        {
            try
            {
                long before = ExchangeApi.CandleStart(api.CandleNow - 120000, 15000);
                Check(ExchangeApi.NativeSeconds(market), "exact native route for Spot or a perpetual");
                int count = market.Contract == null ? 1035 : 60;
                var bars = await api.CandlePage(market, 1, before, count, CancellationToken.None);
                Check(bars.Length > 0 && bars.All(c => c.Time >= before - count * 1000 && c.Time < before
                    && c.QuoteVolume >= 0) && bars.DistinctBy(c => c.Time).Count() == bars.Length, "invalid response");
                Console.WriteLine($"{market.Key} {bars.Length}/{count} seconds, {bars[0].Time}..{bars[^1].Time}");
                foreach (int tf in new[] { 5, 15 })
                {
                    var grouped = await api.CandlePage(market, tf, before, count / tf, CancellationToken.None);
                    Check(grouped.SequenceEqual(ExchangeApi.AggregateBars(bars, tf)), "grouped OHLCV matches real seconds");
                    Console.WriteLine($"{market.Key} {tf}s: {grouped.Length} bars match 1s OHLCV");
                }
            }
            catch (Exception ex) { Console.WriteLine($"{market.Key} {ex.Message}"); errors++; }
        }
        return errors;
    }

    public static async Task<int> Speed(string symbol, long before)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var api = new ExchangeApi(http);
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var catalog = await api.LoadCatalog(new MarketSource(Venue.Binance, Segment.Futures), stop.Token);
        var market = catalog.Markets.Single(m => m.Symbol == symbol && m.Contract?.Product == "usdm");
        Check(ExchangeApi.ContinuousSeconds(market), "perpetual pair from catalog");
        before = ExchangeApi.CandleStart(before, 15000);
        foreach (int tf in new[] { 15, 1, 5, 15 })
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            int seen = 0;
            int count = tf == 1 ? 480 : 440;
            var bars = await api.CandlePage(market, tf, before, count, stop.Token, batch =>
            {
                if (seen == 0) Console.WriteLine($"{watch.ElapsedMilliseconds} ms: first {batch.Length} bars");
                seen += batch.Length;
            });
            Check(bars.Length == seen && bars.Length > 0 && bars.DistinctBy(c => c.Time).Count() == seen &&
                bars.All(c => c.Time >= before - count * tf * 1000 && c.Time < before), "unique bars in requested range");
            Console.WriteLine($"{market.Key} {tf}s {bars.Length}/{count} in {watch.ElapsedMilliseconds} ms");
        }
        return 0;
    }

    public static async Task Run()
    {
        Candle prior = new(Open - 60000, 1, 2, 1, 2, 11);
        Candle future = new(Open, 2, 500, .01, 99, 5000);
        Candle[] seconds = [new(Open, 2, 4, 1, 3, 10), new(Open + 1000, 3, 5, 2, 4, 20), future with { Time = Open + 2000 }];
        Candle[] At(long ms) => ReplayHistory.Slice([prior, future], [], seconds, 60, 0, Open + ms);
        Check(At(0).SequenceEqual([prior]) && At(999).SequenceEqual([prior]), "no open child candle");
        Check(At(1999) is [_, { Close: 3, High: 4, Low: 1, QuoteVolume: 10 }] &&
            At(2000) is [_, { Close: 4, High: 5, Low: 1, QuoteVolume: 30 }], "OHLCV excludes future data");
        Check(At(60000).SequenceEqual([prior, future]) &&
            ReplayHistory.Slice([prior, future], [], [], 60, 0, Open + 59999).SequenceEqual([prior]), "parent appears at close");
        Check(ReplayHistory.Slice([future], [], seconds, 1, 0, Open + 999).Length == 0, "no unclosed seconds");
        Check(ReplayHistory.Slice([], [prior], seconds, 300, Open - 60000, Open + 2000)
            is [{ Close: 4, Open: 1, High: 5, QuoteVolume: 41 }], "combine minutes and seconds without overlapping");
        using var handler = new HistoryHandler();
        using var http = new HttpClient(handler);
        var api = new ExchangeApi(http, new Clock());
        var bars = await api.CandlePage(Spot, 1, Open, 1030, default);
        Check(handler.Calls == 2 && bars.Length == 1030 && bars[0].Time == Open - 1030000 &&
            bars[^1].Time == Open - 1000, "Spot 1s pagination");
        foreach (var market in new[] { Linear, Inverse })
        {
            var batches = new List<Candle[]>();
            var result = await api.CandlePage(market, 1, Open, 30, default, batches.Add);
            Check(result is [{ Time: Open - 2000, Open: 10, High: 11, Close: 11 }, { Time: Open - 1000 }] &&
                result[0].QuoteVolume == (market == Inverse ? 100100 : 10011) && batches[0][0].Time == Open - 1000,
                "publish newest first, aggregate same-ms trades across pages by ID, honor contract unit");
            int before = handler.Calls;
            Check((await api.CandlePage(market, 1, Open, 30, default)).SequenceEqual(result) && handler.Calls == before,
                "closed seconds and empty intervals are reused on exact market only");
            foreach (var tf in new[] { 5, 15 })
                Check((await api.CandlePage(market, tf, Open, 30 / tf, default)).SequenceEqual(ExchangeApi.AggregateBars(result, tf))
                    && handler.Calls == before, "sparse futures seconds reused for 5s and 15s");
        }
        Check(handler.Hosts.SetEquals(["api.binance.com", "fapi.binance.com", "dapi.binance.com"]), "Binance endpoints");
        int calls = handler.Calls;
        Check((await api.CandlePage(Linear, 1, api.FuturesSecondsStart, 10, default)).Length == 0 &&
            calls == handler.Calls && !ExchangeApi.BinanceTradeSeconds(Linear, 60) &&
            !ExchangeApi.BinanceTradeSeconds(Spot with { Venue = Venue.Alpha }, 1), "48h limit and Binance scope");
        var perp = Linear with { Contract = Linear.Contract! with
            { Perpetual = true, BinancePair = Linear.Symbol, BinanceContractType = "PERPETUAL" } };
        Check(ExchangeApi.ContinuousSeconds(perp) &&
            !ExchangeApi.ContinuousSeconds(perp with { Symbol = "BTCUSDC" }) &&
            !ExchangeApi.ContinuousSeconds(perp with { Symbol = "BTCUSDT_261225" }), "never route a different contract into a continuous pair");
        long old = Open - 7 * 86400000L;
        var chart = await api.CandlePage(perp, 15, old, 440, default);
        Check(chart.Length == 440 && chart[0].Time == old - 6600000 && chart[^1].QuoteVolume == 225 &&
            handler.Calls == calls + 5, "110 minutes of 15s candles from five native pages beyond the aggTrades window");
        var switched = await api.CandlePage(perp, 5, old, 440, default);
        Check(switched.Length == 440 && switched[^1].QuoteVolume == 75 && handler.Calls == calls + 5,
            "5s chart reuses exact seconds without re-fetching");
        Console.WriteLine("Replay boundaries, Binance Spot and USD-M/COIN-M seconds passed.");
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(Open + 300000);
    }

    private sealed class HistoryHandler : HttpMessageHandler
    {
        public int Calls;
        public bool Fail;
        public bool Continuous;
        public readonly TaskCompletionSource Refill = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool DelayRefill;
        public long BufferedThrough;
        public readonly HashSet<string> Hosts = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (Fail) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            var uri = request.RequestUri!;
            lock (Hosts) Hosts.Add(uri.Host);
            var q = uri.Query.TrimStart('?').Split('&').Select(x => x.Split('=')).ToDictionary(x => x[0], x => x[1]);
            if (uri.AbsolutePath.EndsWith("aggTrades"))
            {
                if (Continuous)
                {
                    long first = long.Parse(q["startTime"]);
                    int size = (int)((long.Parse(q["endTime"]) + 1 - first) / 1000);
                    if (DelayRefill && first == Open + 240000 && q["symbol"] == Inverse.Symbol)
                    {
                        Refill.TrySetResult();
                        return Delayed();
                    }
                    if (q["symbol"] == Inverse.Symbol) BufferedThrough = first + size * 1000L;
                    return Reply(Enumerable.Range(0, size).Select(i => new { a = i, T = first + i * 1000, p = 8, q = 2 }));

                    async Task<HttpResponseMessage> Delayed()
                    {
                        await Release.Task.WaitAsync(ct);
                        return await Reply(Enumerable.Range(0, size).Select(i => new { a = i, T = first + i * 1000, p = 8, q = 2 }));
                    }
                }
                Check(q["symbol"] == (uri.Host == "dapi.binance.com" ? Inverse.Symbol : Linear.Symbol), "exact contract");
                if (q.TryGetValue("fromId", out string? id))
                {
                    Check(!q.ContainsKey("startTime") && !q.ContainsKey("endTime"), "inclusive ID cursor");
                    return Reply(Enumerable.Range(int.Parse(id), int.Parse(q["limit"])).Select(i =>
                        i == 1001 ? Fill(i, 2000, 11) : Fill(i, 1000, 12)));
                }
                if (!q.ContainsKey("startTime")) return Reply(Enumerable.Range(3502, 1000).Select(i => Fill(i, 1000, 12)));
                Check(long.Parse(q["startTime"]) == Open - 30000 && long.Parse(q["endTime"]) == Open - 1, "initial time window");
                return Reply(Enumerable.Range(1, 1000).Select(i => Fill(i, 2000, 10)));
            }
            long start = long.Parse(q["startTime"]), end = long.Parse(q["endTime"]) + 1;
            int step = q["interval"] switch { "1s" => 1000, "5m" => 300000, _ => 60000 };
            int count = int.Parse(q["limit"]);
            if (uri.AbsolutePath.EndsWith("continuousKlines"))
            {
                Check(q["pair"] == Linear.Symbol && q["contractType"] == "PERPETUAL" && q["interval"] == "1s" &&
                    count <= 1500 && end - start == 1000 * count, "native perpetual page");
                return Reply(Enumerable.Range(0, count).Select(i => new object[]
                    { start + i * step, 10, 12, 9, 11, 1, start + i * step + 999, 15, 1 }));
            }
            Check(count <= 1000 && end - start == step * count, "bounded kline range");
            return Reply(Enumerable.Range(0, count).Select(i => new object[] { start + i * step, 10, 12, 9, 11, 0, 0, 15 }));

            static object Fill(int id, int age, int price) => new { a = id, T = Open - age, p = price, q = 1 };
            static Task<HttpResponseMessage> Reply(object rows) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(JsonSerializer.Serialize(rows)) });
        }
    }
}
