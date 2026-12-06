namespace ThinMarketMonitor;

internal sealed class PlayerTapeSeries
{
    private readonly List<Tick> ticks = new(32);
    private readonly List<TracePoint> trace = new(32);
    private readonly List<PlayerTapeRow> members = new(8);
    public IReadOnlyList<Tick> Ticks => ticks;
    public IReadOnlyList<TracePoint> Trace => trace;

    internal readonly record struct Tick(PlayerTapeRow Row, long From, decimal Low, decimal High, decimal OlderBucket,
        double Amount, double Dollars, double Coins, int Count, int Levels, bool Hidden = false);
    internal readonly record struct TracePoint(PlayerTapeRow Row, Tick? Visible);

    public void Read(IEnumerable<PlayerTapeRow> trades, long at, Func<decimal, decimal> bucketOf, PlayerLadderSettings options,
        PlayerVolume volume, Func<long, long, bool>? crossesGap = null)
    {
        ticks.Clear();
        trace.Clear();
        members.Clear();
        long stack = options.StackMilliseconds * 1000L;
        var unit = options.TapeUnit == PlayerAmountUnit.Dollars && !volume.CanShowDollars ? PlayerAmountUnit.Coins : options.TapeUnit;
        bool thresholdAvailable = unit == options.TapeUnit;
        Tick? current = null;
        foreach (var row in trades)
        {
            long age = at - row.At;
            if (age >= PlayerState.TradeWindow) break;
            if (age < 0) continue;
            var print = row.Print;
            double size = volume.Amount(print.Price, print.Size, unit);
            double dollars = volume.Dollars(print.Price, print.Size);
            double coins = volume.Coins(print.Price, print.Size);
            decimal bucket = bucketOf(print.Price);
            if (current is { } prior && CanJoin(prior, row, bucket, stack) && crossesGap?.Invoke(row.At, prior.From) != true)
            {
                current = prior with
                {
                    From = row.At, Low = Math.Min(prior.Low, bucket), High = Math.Max(prior.High, bucket), OlderBucket = bucket,
                    Amount = prior.Amount + size, Dollars = prior.Dollars + dollars, Coins = prior.Coins + coins, Count = prior.Count + 1,
                    Levels = prior.Levels + (prior.OlderBucket == bucket ? 0 : 1)
                };
                members.Add(row);
                continue;
            }
            if (current is { } finished) Append(finished);
            current = new(row, row.At, bucket, bucket, bucket, size, dollars, coins, 1, 1);
            members.Clear();
            members.Add(row);
        }
        if (current is { } last) Append(last);

        void Append(Tick tick)
        {
            bool hidden = thresholdAvailable && tick.Amount < (double)options.TradeMinimum;
            if (!hidden || options.MarkHiddenTrades) ticks.Add(tick with { Hidden = hidden });
            if (!options.MarkHiddenTrades) return;
            if (hidden)
                foreach (var member in members) trace.Add(new(member, null));
            else trace.Add(new(tick.Row, tick));
        }
    }

    private static bool CanJoin(Tick recent, PlayerTapeRow older, decimal bucket, long stack)
    {
        var print = recent.Row.Print;
        var previous = older.Print;
        if (print.Side == PlayerSide.Unknown || previous.Side != print.Side) return false;
        if (print.Side == PlayerSide.Buy ? bucket > recent.OlderBucket : bucket < recent.OlderBucket) return false;
        string? aggressor = print.Side == PlayerSide.Buy ? print.BidOrder : print.AskOrder;
        string? previousAggressor = print.Side == PlayerSide.Buy ? previous.BidOrder : previous.AskOrder;
        if (aggressor != null || previousAggressor != null) return aggressor != null && aggressor == previousAggressor;
        // A shared timestamp alone is not evidence that separate executions belong to the same order.
        return stack > 0 && recent.Row.At / stack == older.At / stack;
    }

    public static double RightEdge(double lane, double age, PlayerTapeMotion motion) =>
        lane - 2 - Math.Max(0, age) * lane * (motion == PlayerTapeMotion.Fast ? 1.7 : 1);

    public static double Width(Tick tick, double rowHeight) => tick.Levels * rowHeight;
}
