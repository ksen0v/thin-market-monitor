namespace ThinMarketMonitor;

internal sealed class PlayerPriceGrid(decimal? recordedTick, decimal? catalogTick = null)
{
    private decimal? observedTick;
    private decimal? center;
    private PlayerLadderSettings? previous;
    private bool manual;
    private PercentSide? percentAsks, percentBids;
    private int percentOffset;
    private bool Percent => previous?.Aggregation == PlayerAggregation.Percent;

    public decimal Step { get; private set; }
    public decimal Tick { get; private set; }
    public bool CanShareBucket => Percent || Step > Tick;
    public decimal? CatalogTick { get; set; } = catalogTick;
    public decimal? Center => center;
    public decimal? BestBid { get; private set; }
    public decimal? BestAsk { get; private set; }
    public decimal? Reference { get; private set; }

    public void Show(PlayerBookView? view, PlayerLadderSettings options, int rows)
    {
        BestBid = view is { BookIssue: null, Bids.Length: > 0 } ? view.Bids[0].Price : null;
        BestAsk = view is { BookIssue: null, Asks.Length: > 0 } ? view.Asks[0].Price : null;
        Reference = BestBid is { } bid && BestAsk is { } ask ? bid + (ask - bid) / 2 : BestBid ?? BestAsk;
        if (Reference is not { }) return;
        decimal tick = recordedTick is > 0 and <= 1_000_000_000m ? recordedTick.Value :
            CatalogTick is > 0 and <= 1_000_000_000m && FitsTick(view!, CatalogTick.Value) ? CatalogTick.Value :
            options.PriceTick > 0 ? options.PriceTick : (observedTick ??= EstimateTick(view!));
        bool scaleChanged = previous == null || previous.Aggregation != options.Aggregation ||
            previous.Group != options.Group || previous.Percent != options.Percent || Tick != tick;
        bool resumeCenter = previous?.AutoCenter == false && options.AutoCenter;
        if (previous?.Aggregation != options.Aggregation || resumeCenter) manual = false;
        previous = options;
        Tick = tick;
        if (Percent)
        {
            Step = Tick;
            percentAsks = percentAsks?.Resize(rows / 2);
            percentBids = percentBids?.Resize(rows - rows / 2);
            bool missingSide = BestAsk.HasValue && percentAsks == null || BestBid.HasValue && percentBids == null;
            if (scaleChanged || !center.HasValue || !manual && options.AutoCenter && (missingSide || !QuotesVisible(rows)))
            {
                if (!manual) percentOffset = 0;
                CenterPercent(rows);
            }
            return;
        }

        if (scaleChanged)
        {
            Step = Tick * options.Group;
            center = center is { } old ? Bucket(old) : null;
        }
        decimal target = FollowPrice(rows);
        if (!center.HasValue || !manual && options.AutoCenter &&
            (WideSpread(rows) ? RowOf(target, rows) == null : !QuotesVisible(rows)))
            center = Bucket(target);
    }

    public void Recenter(int rows)
    {
        manual = false;
        if (Step <= 0 || !Reference.HasValue) return;
        if (Percent)
        {
            percentOffset = 0;
            CenterPercent(rows);
        }
        else center = Bucket(FollowPrice(rows));
    }

    public void Scroll(int rows)
    {
        if (center is not { } price || rows == 0) return;
        manual = true;
        if (Percent)
        {
            percentOffset = (int)Math.Clamp((long)percentOffset + rows, -int.MaxValue, int.MaxValue);
            return;
        }
        decimal shift = Step * Math.Abs(rows);
        center = rows < 0 ? Math.Max(0, price - shift) :
            shift <= decimal.MaxValue - price ? price + shift : Bucket(decimal.MaxValue);
    }

    public decimal Bucket(decimal price) => price - price % Step;

    public decimal PriceBucket(decimal price)
    {
        if (center == null) return price;
        if (!Percent) return Bucket(price);
        var side = IsAsk(price) ? percentAsks : percentBids;
        return side is { } band ? band.Price(band.Index(price), true) ?? price : price;
    }

    public decimal? RowPrice(int row, int rows)
    {
        if (center is not { } price) return null;
        if (Percent)
        {
            decimal index = rows / 2 - 1L + percentOffset - row;
            return index >= 0 ? percentAsks?.Price(index, manual) : percentBids?.Price(-index - 1, manual);
        }
        decimal shift = Step * (rows / 2 - row);
        if (shift > decimal.MaxValue - price) return null;
        decimal result = price + shift;
        return result >= 0 ? result : null;
    }

    public int? RowOf(decimal price, int rows)
    {
        if (center == null || Step <= 0) return null;
        if (Percent && !manual)
        {
            var side = IsAsk(price) ? percentAsks : percentBids;
            if (side is not { } band || !band.Includes(price)) return null;
        }
        double display = DisplayRow(price, rows);
        if (display < 0 || display >= rows) return null;
        int row = (int)display;
        return RowPrice(row, rows) != null ? row : null;
    }

    public double DisplayRow(decimal price, int rows)
    {
        if (!Percent) return rows / 2 + Math.Round((double)(center!.Value - Bucket(price)) / (double)Step);
        double split = rows / 2 + (double)percentOffset;
        if (IsAsk(price))
            return percentAsks is { } asks ? split - 1 - (double)asks.Index(price) : double.NegativeInfinity;
        return percentBids is { } bids ? split + (double)bids.Index(price) : double.PositiveInfinity;
    }

    private bool IsAsk(decimal price) => percentBids == null || percentAsks != null && price >= center;
    public BookSide SideOf(decimal price) => (Percent ? !IsAsk(price) : price < Reference) ? BookSide.Bid : BookSide.Ask;

    public decimal LimitPrice(decimal price, BookSide side)
    {
        if (side == BookSide.Ask && BestBid is { } bid && price <= bid)
            return bid - bid % Tick + Tick;
        if (side == BookSide.Bid && BestAsk is { } ask && price >= ask)
            return Math.Max(0, ask - ask % Tick - Tick);
        return price;
    }

    private bool QuotesVisible(int rows)
    {
        int? ask = BestAsk is { } a ? RowOf(a, rows) : null;
        int? bid = BestBid is { } b ? RowOf(b, rows) : null;
        // A compressed book reserves a row at its spread so the bid needs another slot.
        return (!BestAsk.HasValue || ask.HasValue) && (!BestBid.HasValue || bid.HasValue) &&
            (!CanShareBucket || !ask.HasValue || bid != rows - 1);
    }

    private bool WideSpread(int rows) =>
        BestBid is { } bid && BestAsk is { } ask && ask - bid > Step * Math.Max(1, rows - 2);

    private decimal FollowPrice(int rows) => WideSpread(rows) ? BestBid!.Value : Reference!.Value;

    private void CenterPercent(int rows)
    {
        center = Reference;
        percentAsks = BestAsk is { } ask ? PercentSide.Create(ask, Tick, previous!.Percent, rows / 2, 1) : null;
        percentBids = BestBid is { } bid ? PercentSide.Create(bid, Tick, previous!.Percent, rows - rows / 2, -1) : null;
    }

    private readonly record struct PercentSide(decimal Best, decimal Tick, decimal Radius, decimal Levels, int Rows, int Direction)
    {
        public static PercentSide Create(decimal best, decimal tick, decimal percent, int rows, int direction)
        {
            decimal radius = best * (percent / 100m);
            decimal levels = WholeTicks(radius, tick) + 1;
            if (direction < 0 && radius == best && best % tick == 0) levels = Math.Max(1, levels - 1);
            return new(best, tick, radius, levels, Math.Max(1, (int)Math.Min(rows, levels)), direction);
        }

        public PercentSide Resize(int rows) => this with { Rows = Math.Max(1, (int)Math.Min(rows, Levels)) };
        public bool Includes(decimal price) => Direction * (price - Best) <= Radius;

        // Partition the depth in whole exchange ticks. Each side starts at its own best price.
        public decimal? Price(decimal index, bool extend)
        {
            if (!extend && index >= Rows) return null;
            decimal ticks = Rows > 1 && index == Rows - 1 ? Levels - 1 : decimal.Floor(index * Levels / Rows);
            decimal shift = ticks * Tick;
            if (Direction > 0 && shift > decimal.MaxValue - Best) return null;
            decimal price = Best + Direction * shift;
            return price > 0 ? price : null;
        }

        public decimal Index(decimal price)
        {
            decimal ticks = WholeTicks(Math.Max(0, Direction * (price - Best)), Tick);
            return decimal.Ceiling((ticks + 1) * Rows / Levels) - 1;
        }

        private static decimal WholeTicks(decimal distance, decimal tick) => (distance - distance % tick) / tick;
    }

    private static bool FitsTick(PlayerBookView view, decimal tick) =>
        view.Bids.Take(64).Concat(view.Asks.Take(64)).All(level => level.Price % tick == 0);

    internal static decimal EstimateTick(PlayerBookView view)
    {
        decimal gcd = 0, nearest = decimal.MaxValue, smallest = decimal.MaxValue;
        int count = 0;
        Include(view.Bids);
        Include(view.Asks);
        if (gcd == 0) return .01m;
        if (count >= 4 && gcd >= nearest / 2) return Math.Min(gcd, 1_000_000_000m);
        decimal fine = .01m;
        if (smallest < 1)
            while (fine > smallest / 1000 && fine > .0000000000000000000000000001m) fine /= 10m;
        return Common(gcd, fine);

        void Include(PlayerLevel[] side)
        {
            decimal previous = 0;
            for (int i = 0; i < Math.Min(64, side.Length); i++)
            {
                decimal price = side[i].Price;
                if (price <= 0) continue;
                gcd = Common(gcd, price);
                smallest = Math.Min(smallest, price);
                if (previous != 0 && price != previous) nearest = Math.Min(nearest, Math.Abs(price - previous));
                previous = price;
                count++;
            }
        }

        static decimal Common(decimal a, decimal b)
        {
            while (b != 0) (a, b) = (b, a % b);
            return a;
        }
    }
}
