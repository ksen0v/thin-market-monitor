namespace ThinMarketMonitor;

internal readonly record struct PlayerSimAction(PlayerSide Side, bool AtMarket, PlayerAmountUnit Unit = PlayerAmountUnit.Auto)
{
    public static PlayerSimAction FromClick(BookSide side, bool right) => (side, right) switch
    {
        (BookSide.Ask, false) => new(PlayerSide.Buy, true),
        (BookSide.Ask, true) => new(PlayerSide.Sell, false),
        (BookSide.Bid, false) => new(PlayerSide.Buy, false),
        _ => new(PlayerSide.Sell, true)
    };
}

internal readonly record struct PlayerSimFill(long At, decimal Price, double Amount, double Coins);
internal sealed record PlayerSimPosition(PlayerSide Side, decimal Entry, decimal? Exit, double Coins, double? Dollars,
    double? Profit, string ProfitUnit, decimal? BreakEven);
internal readonly record struct PlayerSimLimit(int Id, PlayerSide Side, decimal Price);
internal sealed record PlayerSimMark(string Text, PlayerSide Side, decimal? Price, bool Pending, PlayerSimPosition? Position,
    IReadOnlyList<PlayerSimLimit> Limits);

internal sealed class PlayerSimOrder(long at, PlayerSimAction action, decimal price, decimal amount)
{
    public long At { get; } = at;
    public PlayerSimAction Action { get; } = action;
    public decimal Price { get; } = price;
    public double Requested { get; } = (double)amount;
    public long ScanThrough { get; set; } = at;
    public long? CancelledAt { get; set; }
    public List<PlayerSimFill> Fills { get; } = [];
    public double Executed { get; private set; }
    public bool CanScan => !Action.AtMarket && !CancelledAt.HasValue && !Complete(Executed);
    public bool Complete(double filled) => filled >= Requested * (1 - 1e-12);

    public PlayerSimFill Take(PlayerVolume volume, long time, decimal px, decimal rawSize, bool close = false)
    {
        double coins = volume.Coins(px, rawSize);
        double available = close ? volume.PositionSize(px, coins) : volume.Amount(px, rawSize, Action.Unit);
        double taken = Math.Min(available, Math.Max(0, Requested - Executed));
        if (taken <= 0) return default;
        var fill = new PlayerSimFill(time, px, taken, coins * taken / available);
        Fills.Add(fill);
        Executed += taken;
        return fill;
    }

    public void Cancel(long time)
    {
        CancelledAt = time;
        Fills.RemoveAll(fill => fill.At > time);
        Executed = Fills.Sum(fill => fill.Amount);
    }
}

internal sealed class PlayerSimulation(PlayerMarket[] markets)
{
    private readonly List<PlayerSimOrder>[] orders = markets.Select(_ => new List<PlayerSimOrder>()).ToArray();
    private readonly PlayerVolume[] volumes = markets.Select(source => new PlayerVolume(source)).ToArray();

    public bool Enter(int market, long time, PlayerSimAction action, decimal price, decimal amount, PlayerBookView book)
    {
        if (book.BookIssue != null || amount <= 0 || !action.AtMarket && price <= 0 ||
            action.Unit == PlayerAmountUnit.Dollars && !volumes[market].CanShowDollars) return false;
        var order = new PlayerSimOrder(time, action, price, amount);
        if (action.AtMarket && !Execute(order, volumes[market], book, close: false)) return false;
        orders[market].Add(order);
        return true;
    }

    public bool ClosePosition(int market, long time, PlayerBookView book)
    {
        var volume = volumes[market];
        if (book.BookIssue != null || Position(orders[market], volume, time, book) is not { Exit: { } exit } open) return false;
        var side = open.Side == PlayerSide.Buy ? PlayerSide.Sell : PlayerSide.Buy;
        var order = new PlayerSimOrder(time, new(side, true, PlayerAmountUnit.Coins), exit, (decimal)volume.PositionSize(exit, open.Coins));
        if (!Execute(order, volume, book, close: true)) return false;
        orders[market].Add(order);
        return true;
    }

    private static bool Execute(PlayerSimOrder order, PlayerVolume volume, PlayerBookView book, bool close)
    {
        var levels = order.Action.Side == PlayerSide.Buy ? book.Asks : book.Bids;
        foreach (var level in levels)
        {
            order.Take(volume, order.At, level.Price, level.Size, close);
            if (order.Complete(order.Executed)) break;
        }
        return order.Executed > 0;
    }

    public long? ScanFrom(long target)
    {
        long from = target;
        foreach (var order in orders.SelectMany(market => market))
            if (order.CanScan) from = Math.Min(from, order.ScanThrough);
        return from < target ? from : null;
    }

    public void Advance(long target, IEnumerable<PlayerEvent> prints)
    {
        var pending = orders.Select(list => list.Where(order => order.CanScan && order.ScanThrough < target)
            .OrderBy(order => order.At).ToArray()).ToArray();
        int remaining = pending.Sum(list => list.Length);
        foreach (var entry in prints)
        {
            var volume = volumes[entry.Market];
            foreach (var print in entry.Prints!)
            {
                decimal available = print.Size;
                foreach (var order in pending[entry.Market])
                {
                    if (available <= 0) break;
                    if (!order.CanScan || entry.At <= order.ScanThrough) continue;
                    bool crossed = order.Action.Side == PlayerSide.Buy
                        ? print.Side == PlayerSide.Sell && print.Price < order.Price
                        : print.Side == PlayerSide.Buy && print.Price > order.Price;
                    if (!crossed) continue;
                    double budget = volume.Amount(order.Price, available, order.Action.Unit);
                    var fill = order.Take(volume, entry.At, order.Price, available);
                    if (budget > 0) available -= available * (decimal)Math.Min(1, fill.Amount / budget);
                    if (!order.CanScan && --remaining == 0) return;
                }
            }
        }
        foreach (var order in pending.SelectMany(list => list)) order.ScanThrough = target;
    }

    public void Cancel(int market, long time, int? id = null)
    {
        if (id is { } index)
        {
            var list = orders[market];
            if (index >= 0 && index < list.Count && !list[index].Action.AtMarket &&
                list[index].At <= time && IsPending(list[index], time)) list[index].Cancel(time);
            return;
        }
        FindPending(market, time)?.Cancel(time);
    }

    public PlayerSimMark? View(int market, long time, PlayerBookView? book = null)
    {
        var order = FindPending(market, time) ?? Find(market, time);
        if (order == null) return null;
        var fills = order.Fills.Where(fill => fill.At <= time).ToArray();
        double done = fills.Sum(fill => fill.Amount), coins = fills.Sum(fill => fill.Coins);
        bool cancelled = order.CancelledAt <= time;
        bool complete = order.Complete(done);
        string unit = volumes[market].Label(order.Action.Unit);
        string size = $"{PlayerAppearance.Amount(done)} / {PlayerAppearance.Amount(order.Requested)} {unit}";
        string direction = order.Action.Side == PlayerSide.Buy ? "Лонг" : "Шорт";
        string limit = order.Action.Side == PlayerSide.Buy ? "Лимит покупки" : "Лимит продажи";
        decimal? average = coins > 0 ? (decimal)(fills.Sum(fill => (double)fill.Price * fill.Coins) / coins) : null;
        decimal? marker = order.Action.AtMarket ? average : order.Price;
        string state = cancelled ? "отменён" : complete ? "исполнен" : done > 0 ? "частично" : "ожидает";
        string text = order.Action.AtMarket ? $"{direction} · {size}" : $"{limit} · {state}";
        List<PlayerSimLimit> limits = [];
        for (int i = orders[market].Count - 1; i >= 0; i--)
        {
            var limitOrder = orders[market][i];
            if (!limitOrder.Action.AtMarket && limitOrder.At <= time && IsPending(limitOrder, time))
                limits.Add(new(i, limitOrder.Action.Side, limitOrder.Price));
        }
        return new(text, order.Action.Side, cancelled ? null : marker, !order.Action.AtMarket && !cancelled && !complete,
            Position(orders[market], volumes[market], time, book), limits);
    }

    private static PlayerSimPosition? Position(List<PlayerSimOrder> orders, PlayerVolume volume, long time, PlayerBookView? book)
    {
        var executions = orders.Where(order => order.At <= time)
            .SelectMany(order => order.Fills.Where(fill => fill.At <= time).Select(fill => (order.Action.Side, Fill: fill)))
            .OrderBy(execution => execution.Fill.At);
        var lots = new LinkedList<(decimal Price, double Size)>();
        PlayerSide direction = PlayerSide.Unknown;
        double realized = 0;
        foreach (var (side, fill) in executions)
        {
            double size = volume.PositionSize(fill.Price, fill.Coins);
            while (direction != side && size > 0 && lots.First is { } oldest)
            {
                var (price, openSize) = oldest.Value;
                realized += volume.QuoteSlope(direction, Math.Min(size, openSize), price) * (double)(fill.Price - price);
                double tolerance = Math.Max(size, openSize) * 1e-12;
                if (size + tolerance >= openSize)
                {
                    size = size - openSize <= tolerance ? 0 : size - openSize;
                    lots.RemoveFirst();
                }
                else
                {
                    oldest.Value = (price, openSize - size);
                    size = 0;
                }
            }
            if (size > 0)
            {
                if (lots.Count == 0) realized = 0;
                direction = side;
                lots.AddLast((fill.Price, size));
            }
        }
        if (lots.Count == 0) return null;

        double remaining = lots.Sum(lot => lot.Size);
        decimal average = lots.Count == 1 ? lots.First!.Value.Price :
            volume.AverageEntry(remaining, lots.Sum(lot => volume.EntryCost(lot.Price, lot.Size)));
        decimal? exit = book is { BookIssue: null } ? direction switch
        {
            PlayerSide.Buy when book.Bids.Length > 0 => book.Bids[0].Price,
            PlayerSide.Sell when book.Asks.Length > 0 => book.Asks[0].Price,
            _ => null
        } : null;
        return volume.MarkPosition(direction, remaining, average, exit, realized);
    }

    private PlayerSimOrder? FindPending(int market, long time)
    {
        PlayerSimOrder? newest = null;
        for (int i = orders[market].Count - 1; i >= 0; i--)
        {
            var order = orders[market][i];
            if (!order.Action.AtMarket && order.At <= time && (newest == null || order.At > newest.At) && IsPending(order, time))
                newest = order;
        }
        return newest;
    }

    private PlayerSimOrder? Find(int market, long time)
    {
        PlayerSimOrder? newest = null;
        for (int i = orders[market].Count - 1; i >= 0; i--)
        {
            var order = orders[market][i];
            if (order.At <= time && (newest == null || order.At > newest.At)) newest = order;
        }
        return newest;
    }

    private static bool IsPending(PlayerSimOrder order, long time) => !(order.CancelledAt <= time) &&
        !order.Complete(order.Fills.Where(fill => fill.At <= time).Sum(fill => fill.Amount));
}
