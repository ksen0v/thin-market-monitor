namespace ThinMarketMonitor;

internal sealed class PlayerDepthWindow(PlayerMarket source, decimal percent)
{
    public const decimal DefaultPercent = 2m;
    private readonly PlayerBook full = new(source);
    private Band? priorBids, priorAsks;

    private readonly record struct Band(decimal Min, decimal Max)
    {
        public bool Contains(decimal price) => price >= Min && price <= Max;
    }

    public PlayerEvent? Project(PlayerEvent entry, PlayerBook recorded)
    {
        switch (entry.Kind)
        {
            case PlayerEventKind.BookSnapshot:
                full.Apply(entry);
                (priorBids, priorAsks) = Bands(full.BestPrice(BookSide.Bid), full.BestPrice(BookSide.Ask));
                return entry with { Bids = Levels(full, BookSide.Bid, priorBids).ToArray(),
                    Asks = Levels(full, BookSide.Ask, priorAsks).ToArray() };
            case PlayerEventKind.BookDelta:
                if (!full.BookReady) return null;
                var changedBids = new List<PlayerLevel>();
                var changedAsks = new List<PlayerLevel>();
                full.Apply(entry, (side, level) => (side == BookSide.Bid ? changedBids : changedAsks).Add(level));
                var (bidBand, askBand) = Bands(full.BestPrice(BookSide.Bid), full.BestPrice(BookSide.Ask));
                // Changes inside the shared range come straight from the feed. A moved range
                // also needs removals and the current sizes of levels that just entered view.
                var bids = ProjectSide(recorded, BookSide.Bid, changedBids, priorBids, bidBand);
                var asks = ProjectSide(recorded, BookSide.Ask, changedAsks, priorAsks, askBand);
                (priorBids, priorAsks) = (bidBand, askBand);
                return bids.Length == 0 && asks.Length == 0 ? null : entry with { Bids = bids, Asks = asks };
            case PlayerEventKind.BookGap:
                full.Apply(entry);
                priorBids = priorAsks = null;
                return entry;
            case PlayerEventKind.OrderSnapshot when entry.Orders is { } orders:
                decimal? bestBid = null, bestAsk = null;
                foreach (var order in orders)
                {
                    if (order.Side == BookSide.Bid && (bestBid == null || order.Price > bestBid)) bestBid = order.Price;
                    if (order.Side == BookSide.Ask && (bestAsk == null || order.Price < bestAsk)) bestAsk = order.Price;
                }
                var (orderBids, orderAsks) = Bands(bestBid, bestAsk);
                return entry with { Orders = orders.Where(order =>
                    (order.Side == BookSide.Bid ? orderBids : orderAsks)?.Contains(order.Price) == true).ToArray() };
            default:
                return entry;
        }
    }

    private PlayerLevel[] ProjectSide(PlayerBook recorded, BookSide side, List<PlayerLevel> changes, Band? before, Band? after)
    {
        changes.RemoveAll(level => before?.Contains(level.Price) != true || after?.Contains(level.Price) != true);
        if (before != after)
        {
            foreach (var removed in Difference(recorded, side, before, after)) changes.Add(new(removed.Price, 0));
            changes.AddRange(Difference(full, side, after, before));
        }
        return changes.ToArray();
    }

    private (Band? Bids, Band? Asks) Bands(decimal? bid, decimal? ask)
    {
        if (bid == null && ask == null) return (null, null);
        decimal mid = bid is { } b && ask is { } a ? b + (a - b) / 2m : (bid ?? ask!.Value);
        decimal fraction = percent / 100m;
        decimal radius = mid > 1m && fraction > decimal.MaxValue / mid ? decimal.MaxValue : mid * fraction;
        decimal lower = Math.Max(0, mid - radius);
        decimal upper = radius > decimal.MaxValue - mid ? decimal.MaxValue : mid + radius;
        // Keep the best price on each side so a spread wider than the band remains visible.
        return (Around(bid), Around(ask));

        Band? Around(decimal? best) => best is { } price ? new(Math.Min(lower, price), Math.Max(upper, price)) : null;
    }

    private static IEnumerable<PlayerLevel> Levels(PlayerBook book, BookSide side, Band? band) =>
        band is { } range ? book.Between(side, range.Min, range.Max) : [];

    private static IEnumerable<PlayerLevel> Difference(PlayerBook book, BookSide side, Band? include, Band? exclude)
    {
        if (include is not { } range) yield break;
        if (exclude is not { } other)
        {
            foreach (var level in Levels(book, side, range)) yield return level;
            yield break;
        }
        if (range.Min < other.Min)
            foreach (var level in book.Between(side, range.Min, Math.Min(range.Max, other.Min)))
                if (level.Price < other.Min) yield return level;
        if (range.Max > other.Max)
            foreach (var level in book.Between(side, Math.Max(range.Min, other.Max), range.Max))
                if (level.Price > other.Max) yield return level;
    }
}
