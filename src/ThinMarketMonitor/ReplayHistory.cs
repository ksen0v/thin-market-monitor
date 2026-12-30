namespace ThinMarketMonitor;

// One bounded buffer per instrument, timeframe and request generation. All ranges are [from, until).
internal sealed class ReplayHistory(ExchangeApi api, Market market, int frame, long end)
{
    private readonly long unit = frame * 1000L;
    private readonly long offset = ExchangeApi.CandleOffset(market, frame);
    private readonly bool futuresSeconds = ExchangeApi.BinanceTradeSeconds(market, frame);
    private readonly bool ranged = ExchangeApi.HasHistory(market, frame);
    private Candle[] bars = [];
    private Candle[] minutes = [], seconds = [];
    private bool fromLive;
    private long from, until, minutesFrom, minutesUntil, secondsFrom, secondsUntil;
    public bool CanPrepend => ranged && bars.Length < LiveCandles.MaxBars && from > Minimum;
    private long Minimum => futuresSeconds ? api.FuturesSecondsStart : 0;
    internal string? Limit => futuresSeconds ? $"Binance · {Frames.Label(frame)} с {DateTimeOffset.FromUnixTimeMilliseconds(Minimum).ToLocalTime():dd.MM HH:mm:ss} · 48 ч" :
        !ranged ? "Только недавние сделки" : null;
    public Candle[] Preview => bars;
    public long Start(long time) => ExchangeApi.CandleStart(time, unit, offset);
    public long Seek(long time) => Math.Clamp(time, Math.Min(end, bars[0].Time + unit), end);

    // The old live feed was cancelled on the same dispatcher. Its display array is
    // now stable and can be used as the selection preview without a network round trip.
    public void UseSnapshot(Candle[] snapshot)
    {
        fromLive = true;
        bars = snapshot;
        from = snapshot[0].Time;
        until = end;
    }

    public async Task Load(long position, CancellationToken ct)
    {
        if (!ranged)
        {
            var trades = await api.RecentTrades(market, ct);
            if (trades.Length == 0) return;
            var recent = new LiveCandles(frame, offset, ChartVolume.UsesBase(market));
            foreach (var trade in trades.Where(t => t.Time < end))
                recent.Add(trade, ChartVolume.TradeAmount(market, trade));
            // The first bucket may begin before this limited REST sample.
            bars = recent.Snapshot().Skip(1).ToArray();
            until = end;
            return;
        }
        if (position < Minimum) return;
        long anchor = Start(position);
        from = Math.Max(0, anchor - (futuresSeconds ? Math.Max(16, 120 / frame) : CandlePlot.DefaultVisibleBars) * unit);
        until = Math.Min(Start(end) + unit, anchor + (futuresSeconds ? 60 / frame : 120) * unit);
        bars = await Range(frame, from, until, ct);
    }

    public async Task<bool> Prepend(CancellationToken ct)
    {
        if (!CanPrepend) return false;
        long first = Math.Max(0, from - (futuresSeconds ? 240 / frame : 440) * unit);
        var page = await Range(frame, first, from, ct);
        from = first;
        bars = [.. page.TakeLast(LiveCandles.MaxBars - bars.Length), .. bars];
        return page.Length > 0;
    }

    // Only the private buffer may contain future bars. The plot always receives a separate prefix.
    // Load one chunk at a time. The dispatcher can keep drawing the previous buffer
    // until the new data is complete, including the still-open parent candle.
    public async Task<bool> Prepare(long time, int rate, CancellationToken ct, bool seeking = false)
    {
        // Keep at least three virtual minutes in reserve, or the rest of the session.
        long lead = Math.Clamp(rate * 5000L, 180000, 600000);
        if (ranged && until < end && until - time <= Math.Max(lead, (seeking && frame >= 60 ? 60 : 8) * unit))
        {
            // Return each contiguous page to the UI before fetching the next one.
            // Jumping far ahead must not leave a hole in the middle of a zoomed-out chart.
            long chunk = frame >= 60 ? 240 * unit : futuresSeconds ? 180000 : 900000;
            long next = Math.Min(Start(end) + unit, until + chunk);
            var page = await Range(frame, until, next, ct);
            bars = bars.Concat(page).TakeLast(LiveCandles.MaxBars).ToArray();
            until = next;
            return true;
        }
        long minute = ExchangeApi.CandleStart(time, 60000);
        long minuteEnd = ExchangeApi.CandleStart(end, 60000);
        if (frame > 60 && (Start(time) < minutesFrom || minutesUntil < minuteEnd && minutesUntil - time <= 30 * 60000))
        {
            bool restart = Start(time) < minutesFrom || Start(time) > minutesUntil;
            long first = restart ? Start(time) : minutesUntil;
            long next = Math.Min(minuteEnd, minute + 180 * 60000);
            var page = await Optional(60, first, next, ct);
            minutesFrom = restart ? first : Math.Max(minutesFrom, Start(time) - unit);
            minutes = restart ? page : [.. minutes.Where(c => c.Time >= minutesFrom), .. page];
            minutesUntil = next;
            return true;
        }
        long secondEnd = ExchangeApi.CandleStart(end, 1000);
        if ((frame >= 60 || fromLive && frame is 5 or 15) && market.Venue == Venue.Binance &&
            (minute < secondsFrom || secondsUntil < secondEnd && secondsUntil - time <= lead))
        {
            bool restart = minute < secondsFrom || minute > secondsUntil;
            long first = restart ? minute : secondsUntil;
            long next = Math.Min(secondEnd, first + (ExchangeApi.NativeSeconds(market) ? 300000 : 60000));
            if (!ExchangeApi.NativeSeconds(market) && first < api.FuturesSecondsStart)
            {
                next = Math.Min(secondEnd, ExchangeApi.CandleStart(api.FuturesSecondsStart, 60000) + 60000);
                secondsFrom = first;
                seconds = [];
            }
            else
            {
                var page = await Optional(1, first, next, ct);
                secondsFrom = restart ? first : Math.Max(secondsFrom, minute - 600000);
                seconds = restart ? page : [.. seconds.Where(c => c.Time >= secondsFrom), .. page];
            }
            secondsUntil = next;
            return true;
        }
        return false;
    }

    private async Task<Candle[]> Optional(int tf, long first, long last, CancellationToken ct)
    {
        try { return await Range(tf, first, last, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ChartFeatures.ExpectedNetworkError(ex))
        {
            // The completed parent remains usable even when the exchange lacks finer history.
            return [];
        }
    }

    private async Task<Candle[]> Range(int tf, long first, long last, CancellationToken ct)
    {
        if (last <= first) return [];
        if (!fromLive && tf is 5 or 15 && market.Venue == Venue.Binance)
        {
            // Keep the constituent seconds for intrabar playback and immediate scrubbing.
            // A second round trip for the current minute would delay the first partial bar.
            long start = futuresSeconds ? Math.Max(first, Start(api.FuturesSecondsStart + unit - 1)) : first;
            var raw = await Range(1, start, Math.Min(last, ExchangeApi.CandleStart(end, 1000)), ct);
            seconds = first < from ? [.. raw, .. seconds] : [.. seconds, .. raw];
            if (seconds.Length > LiveCandles.MaxBars * frame)
                seconds = seconds[^(LiveCandles.MaxBars * frame)..];
            return ExchangeApi.AggregateBars(raw, tf);
        }
        var result = await Task.Run(() => api.CandlePage(market, tf, last, (int)((last - first) / (tf * 1000L)), ct), ct);
        ct.ThrowIfCancellationRequested();
        return result.Where(c => c.Time >= first && c.Time < last).ToArray();
    }

    public Candle[] Visible(long time) => Slice(bars, minutes, seconds, frame, offset, Math.Min(time, end));

    internal static Candle[] Slice(Candle[] bars, Candle[] minutes, Candle[] seconds, int frame, long offset, long time)
    {
        long size = frame * 1000L;
        long start = ExchangeApi.CandleStart(time, size, offset);
        int count = Array.FindIndex(bars, c => c.Time + size > time);
        if (count < 0) count = bars.Length;
        if (frame == 1 || start == time) return bars[..count];

        long minute = ExchangeApi.CandleStart(time, 60000);
        var pieces = new List<Candle>();
        if (frame > 60)
        {
            pieces.AddRange(minutes.Where(c => c.Time >= start && c.Time + 60000 <= time));
            if (pieces.Count != (minute - start) / 60000) return bars[..count];
        }
        pieces.AddRange(seconds.Where(c => c.Time >= Math.Max(start, minute) && c.Time + 1000 <= time));
        if (pieces.Count == 0) return bars[..count];
        var partial = new Candle(start, pieces[0].Open, pieces.Max(c => c.High), pieces.Min(c => c.Low), pieces[^1].Close,
            pieces.All(c => c.QuoteVolume.HasValue) ? pieces.Sum(c => c.QuoteVolume) : null,
            pieces.All(c => c.BaseVolume.HasValue) ? pieces.Sum(c => c.BaseVolume) : null);
        return [.. bars.AsSpan(0, count), partial];
    }
}
