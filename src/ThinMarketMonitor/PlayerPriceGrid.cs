namespace ThinMarketMonitor;

internal sealed class PlayerPriceGrid(decimal? recordedTick, decimal? catalogTick = null)
{
    private decimal? observedTick;
    private decimal? center;
    private PlayerLadderSettings? previous;
    private bool manual;

    public decimal Step { get; private set; }
    public decimal Tick { get; private set; }
    public decimal? Center => center;
    public decimal? BestBid { get; private set; }
    public decimal? BestAsk { get; private set; }
    public decimal? Reference { get; private set; }

    public void Show(PlayerBookView? view, PlayerLadderSettings options, int rows)
    {
        BestBid = view is { BookIssue: null, Bids.Length: > 0 } ? view.Bids[0].Price : null;
        BestAsk = view is { BookIssue: null, Asks.Length: > 0 } ? view.Asks[0].Price : null;
        Reference = BestBid is { } bid && BestAsk is { } ask ? bid + (ask - bid) / 2 : BestBid ?? BestAsk;
        if (Reference is not { } reference) return;
        observedTick ??= recordedTick is > 0 and <= 1_000_000_000m ? recordedTick :
            catalogTick is > 0 and <= 1_000_000_000m && FitsTick(view!, catalogTick.Value) ? catalogTick : EstimateTick(view!);
        Tick = options.PriceTick > 0 ? options.PriceTick : observedTick.Value;
        bool scaleChanged = previous == null || previous.Aggregation != options.Aggregation ||
            previous.Group != options.Group || previous.Percent != options.Percent || previous.PriceTick != options.PriceTick;
        if (scaleChanged)
        {
            Step = options.Aggregation == PlayerAggregation.Ticks ? Tick * options.Group :
                Math.Min(100_000_000_000_000m, PercentStep(reference, options.Percent, Tick));
            center = center is { } old ? Bucket(old) : null;
        }
        bool resumeCenter = previous?.AutoCenter == false && options.AutoCenter;
        previous = options;
        if (resumeCenter) manual = false;
        decimal target = FollowPrice(rows);
        decimal deadBand = Step * Math.Max(2, rows / 3);
        if (!center.HasValue || !manual && options.AutoCenter && Math.Abs(target - center.Value) > deadBand)
            center = Bucket(target);
    }

    public void Recenter(int rows)
    {
        manual = false;
        if (Step > 0 && Reference.HasValue) center = Bucket(FollowPrice(rows));
    }

    public void Scroll(int rows)
    {
        if (center is not { } price || rows == 0) return;
        manual = true;
        decimal shift = Step * Math.Abs(rows);
        center = rows < 0 ? Math.Max(0, price - shift) :
            shift <= decimal.MaxValue - price ? price + shift : Bucket(decimal.MaxValue);
    }

    public decimal Bucket(decimal price) => price - price % Step;

    public decimal? RowPrice(int row, int rows)
    {
        if (center is not { } price) return null;
        decimal shift = Step * (rows / 2 - row);
        if (shift > decimal.MaxValue - price) return null;
        decimal result = price + shift;
        return result >= 0 ? result : null;
    }

    public int? RowOf(decimal price, int rows)
    {
        if (center is not { } anchor || Step <= 0) return null;
        decimal delta = anchor - Bucket(price);
        if (Math.Abs(delta) > rows * Step) return null;
        int row = rows / 2 + (int)(delta / Step);
        return row >= 0 && row < rows ? row : null;
    }

    public double DisplayRow(decimal price, int rows) =>
        rows / 2 + Math.Round((double)(center!.Value - Bucket(price)) / (double)Step);

    public BookSide SideOf(decimal price) => price < Reference ? BookSide.Bid : BookSide.Ask;

    public decimal LimitPrice(decimal price, BookSide side)
    {
        if (side == BookSide.Ask && BestBid is { } bid && price <= bid)
            return bid - bid % Tick + Tick;
        return price;
    }

    private decimal FollowPrice(int rows)
    {
        if (BestBid is { } bid && BestAsk is { } ask && ask - bid > Step * Math.Max(1, rows - 2))
            return bid;
        return Reference!.Value;
    }

    private static decimal PercentStep(decimal price, decimal percent, decimal tick)
    {
        decimal length = price * (percent / 100);
        decimal remainder = length % tick;
        if (remainder <= 0) return Math.Max(tick, length);
        decimal roundedDown = length - remainder;
        return tick <= decimal.MaxValue - roundedDown ? roundedDown + tick : roundedDown;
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
