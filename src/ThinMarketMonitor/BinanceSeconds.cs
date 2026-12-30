using System.Net.Http;
using System.Text.Json;

namespace ThinMarketMonitor;

internal sealed partial class ExchangeApi
{
    // Only closed seconds are shared. A null value means a confirmed interval without trades.
    private readonly Dictionary<(Market, long), Candle?> secondHistory = [];
    private readonly Queue<(Market, long)> secondOrder = new();

    private async Task<Candle[]> FuturesSecondBars(Market market, int frame, long from, long until,
        CancellationToken ct, Action<Candle[]>? onBatch)
    {
        if (frame == 1) return await FuturesSeconds(market, from, until, ct, onBatch);
        bool native = ContinuousSeconds(market);
        long interval = frame * 1000L;
        var result = new List<Candle>();
        // Join cached and newly queried seconds before publishing a bucket. A REST page can
        // split a 5s/15s bar, and an empty second is valid for a thin market.
        for (long right = until; right > from && (native || right > FuturesSecondsStart);)
        {
            long left = Math.Max(from, right - (native ? 1500000 : right == until ? 60000 : 180000));
            long earliest = native ? 0 : CandleStart(FuturesSecondsStart + interval - 1, interval);
            long last = Math.Min(right, CandleStart(CandleNow, 1000) + 1000);
            var raw = await FuturesSeconds(market, Math.Max(left, earliest), last, ct, null);
            ct.ThrowIfCancellationRequested();
            var batch = AggregateBars(raw, frame);
            result.AddRange(batch);
            if (batch.Length > 0) onBatch?.Invoke(batch);
            right = left;
        }
        return result.OrderBy(c => c.Time).ToArray();
    }

    private async Task<Candle[]> FuturesSeconds(Market market, long from, long until, CancellationToken ct,
        Action<Candle[]>? onBatch)
    {
        bool native = ContinuousSeconds(market);
        from = Math.Max(from, Math.Max(native ? 0 : FuturesSecondsStart, until - LiveCandles.MaxBars * 1000L));
        if (from >= until) return [];
        var bars = new List<Candle>();
        var missing = new List<(long From, long Until)>();
        long stableEnd = CandleStart(CandleNow - 3000, 1000);
        lock (secondHistory)
        {
            for (long end = until; end > from;)
            {
                if (secondHistory.TryGetValue((market, end - 1000), out var cached))
                {
                    if (cached != null) bars.Add(cached);
                    end -= 1000;
                    continue;
                }
                long right = end;
                do { end -= 1000; }
                while (end > from && right - end < (native ? 1_500_000 : 3_600_000) && !secondHistory.ContainsKey((market, end - 1000)));
                missing.Add((end, right));
            }
        }
        ct.ThrowIfCancellationRequested();
        if (bars.Count > 0) onBatch?.Invoke(bars.AsEnumerable().Reverse().ToArray());
        string endpoint = market.Contract!.Product == "coinm" ? Coinm : Usdm;
        string url = endpoint + $"aggTrades?symbol={Uri.EscapeDataString(market.Symbol)}";
        foreach (var (first, last) in missing)
        {
            long right = last;
            if (native)
            {
                try
                {
                    var page = await ContinuousPage(market, first, last, ct);
                    Publish(first, page);
                    continue;
                }
                catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.BadRequest &&
                    first >= FuturesSecondsStart && !ct.IsCancellationRequested)
                {
                    // This contract may only support aggTrades. Do not retry rate-limit responses.
                }
            }
            await ReadSeconds(url, market, first, last, ct, Publish);

            void Publish(long left, Candle[] batch)
            {
                ct.ThrowIfCancellationRequested();
                lock (secondHistory)
                {
                    int i = 0;
                    for (long t = left; t < Math.Min(right, stableEnd); t += 1000)
                    {
                        var bar = i < batch.Length && batch[i].Time == t ? batch[i++] : null;
                        if (secondHistory.TryAdd((market, t), bar)) secondOrder.Enqueue((market, t));
                    }
                    while (secondOrder.Count > 32000) secondHistory.Remove(secondOrder.Dequeue());
                }
                right = left;
                bars.AddRange(batch);
                if (batch.Length > 0) onBatch?.Invoke(batch);
            }
        }
        return bars.OrderBy(c => c.Time).ToArray();
    }

    private async Task<Candle[]> ContinuousPage(Market market, long first, long last, CancellationToken ct)
    {
        var contract = market.Contract!;
        string pair = Uri.EscapeDataString(contract.BinancePair!);
        // The FAPI continuous endpoint accepts both USD-M and COIN-M pairs at 1s.
        string url = Usdm + $"continuousKlines?pair={pair}&contractType={contract.BinanceContractType}" +
            $"&interval=1s&startTime={first}&endTime={last - 1}&limit={(last - first) / 1000}";
        await PaceHistory(Venue.Binance, ct);
        var rows = await Get(url, ct);
        ct.ThrowIfCancellationRequested();
        foreach (var row in rows.EnumerateArray())
            if (row.GetArrayLength() < 9 || row[6].Int() - row[0].Int() != 999)
                throw new JsonException("Binance не вернула секундный интервал");
        return DecodeCandles(market, rows).Where(c => c.Time >= first && c.Time < last && c.Low > 0 &&
            c.High >= Math.Max(c.Open, c.Close) && c.Low <= Math.Min(c.Open, c.Close) && c.QuoteVolume > 0)
            .DistinctBy(c => c.Time).OrderBy(c => c.Time).ToArray();
    }

    private readonly record struct Fill(long Id, long Time, double Price, double Volume);

    private async Task ReadSeconds(string url, Market market, long start, long end, CancellationToken ct,
        Action<long, Candle[]> publish)
    {
        // A sparse range needs only one request. For dense ranges locate both ID boundaries,
        // then read independent pages backwards so the newest complete seconds appear first.
        var first = await Fetch($"startTime={start}&endTime={end - 1}&limit=1000");
        var completed = new List<Candle>();
        Candle? pending = null;
        long expected = -1, previousTime = end;
        if (first.Length == 1000)
        {
            var last = await Fetch($"endTime={end - 1}&limit=1000");
            if (last.Length == 0 || last[^1].Id < first[^1].Id) throw Incomplete();
            Consume(last, first[^1].Id + 1);
            long cursor = last[0].Id;
            while (cursor > first[^1].Id + 1)
            {
                var pages = new List<Task<Fill[]>>(4);
                while (pages.Count < 4 && cursor > first[^1].Id + 1)
                {
                    int count = (int)Math.Min(1000, cursor - first[^1].Id - 1);
                    cursor -= count;
                    pages.Add(Fetch($"fromId={cursor}&limit={count}"));
                }
                foreach (var page in await Task.WhenAll(pages)) Consume(page, first[^1].Id + 1);
            }
        }
        Consume(first, 0);
        if (pending != null) completed.Add(pending);
        Flush(start);

        void Consume(Fill[] page, long minimumId)
        {
            ct.ThrowIfCancellationRequested();
            for (int i = page.Length - 1; i >= 0 && page[i].Id >= minimumId; i--)
            {
                var fill = page[i];
                if (fill.Time < start || fill.Time >= end || fill.Time > previousTime ||
                    expected >= 0 && fill.Id != expected) throw Incomplete();
                expected = fill.Id - 1;
                previousTime = fill.Time;
                long stamp = CandleStart(fill.Time, 1000);
                if (pending == null || pending.Time != stamp)
                {
                    if (pending != null) completed.Add(pending);
                    pending = new(stamp, fill.Price, fill.Price, fill.Price, fill.Price, fill.Volume);
                }
                else pending = pending with { Open = fill.Price, High = Math.Max(pending.High, fill.Price),
                    Low = Math.Min(pending.Low, fill.Price), QuoteVolume = pending.QuoteVolume + fill.Volume };
            }
            // The oldest second may continue on the next page, even at the same millisecond.
            if (completed.Count > 0) Flush(pending!.Time + 1000);
        }

        void Flush(long left)
        {
            completed.Reverse();
            publish(left, completed.ToArray());
            completed.Clear();
        }

        Task<Fill[]> Fetch(string query) => FetchSecondPage(url + "&" + query, market, ct);
        static HttpRequestException Incomplete() => new("Binance вернула неполный диапазон сделок");
    }

    private readonly SemaphoreSlim secondRequests = new(4);
    private readonly object secondBudget = new();
    private long weightMinute, nextRequest;
    private int usedWeight;

    private async Task WaitForSecondBudget(CancellationToken ct)
    {
        while (true)
        {
            long wait;
            lock (secondBudget)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (weightMinute != now / 60000)
                {
                    weightMinute = now / 60000;
                    usedWeight = 0;
                }
                // 20 per aggTrades page. Reserve 300 of the 2400/minute budget for other calls.
                wait = nextRequest - now;
                if (usedWeight + 20 > 2100) wait = Math.Max(wait, 60500 - now % 60000);
                if (wait <= 0)
                {
                    usedWeight += 20;
                    nextRequest = now + 75;
                    return;
                }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(wait), ct).ConfigureAwait(false);
        }
    }

    private async Task<Fill[]> FetchSecondPage(string url, Market market, CancellationToken ct)
    {
        await secondRequests.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WaitForSecondBudget(ct).ConfigureAwait(false);
            using var response = await http.GetAsync(url, ct).ConfigureAwait(false);
            lock (secondBudget)
            {
                if (response.Headers.TryGetValues("X-MBX-USED-WEIGHT-1M", out var values) &&
                    int.TryParse(values.FirstOrDefault(), out int weight))
                    usedWeight = Math.Max(usedWeight, weight);
                if ((int)response.StatusCode is 429 or 418)
                    nextRequest = Math.Max(nextRequest, DateTimeOffset.UtcNow
                        .Add(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1)).ToUnixTimeMilliseconds());
            }
            response.EnsureSuccessStatusCode();
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false),
                cancellationToken: ct).ConfigureAwait(false);
            return json.RootElement.EnumerateArray().Select(row =>
            {
                double price = row.Number("p"), volume = market.Turnover(row.Number("q"), price);
                if (!(price > 0 && volume > 0 && double.IsFinite(volume))) throw new JsonException("Некорректная сделка Binance");
                return new Fill(row.GetProperty("a").GetInt64(), row.GetProperty("T").GetInt64(), price, volume);
            }).ToArray();
        }
        finally { secondRequests.Release(); }
    }
}
