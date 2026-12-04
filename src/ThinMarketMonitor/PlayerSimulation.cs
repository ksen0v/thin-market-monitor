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
internal sealed record PlayerSimMark(string Text, string Detail, PlayerSide Side, decimal? Price, bool Pending);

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

    public PlayerSimFill Take(PlayerVolume volume, long time, decimal px, decimal rawSize)
    {
        double available = volume.Amount(px, rawSize, Action.Unit);
        double taken = Math.Min(available, Math.Max(0, Requested - Executed));
        if (taken <= 0) return default;
        var fill = new PlayerSimFill(time, px, taken, volume.Coins(px, rawSize) * taken / available);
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
        if (action.AtMarket)
        {
            var levels = action.Side == PlayerSide.Buy ? book.Asks : book.Bids;
            foreach (var level in levels)
            {
                order.Take(volumes[market], time, level.Price, level.Size);
                if (order.Complete(order.Executed)) break;
            }
            if (order.Executed == 0) return false;
        }
        orders[market].Add(order);
        return true;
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

    public void Cancel(int market, long time)
    {
        var order = Find(market, time);
        if (order is { Action.AtMarket: false } && IsPending(order, time)) order.Cancel(time);
    }

    public PlayerSimMark? View(int market, long time)
    {
        if (Find(market, time) is not { } order) return null;
        var fills = order.Fills.Where(fill => fill.At <= time).ToArray();
        double done = fills.Sum(fill => fill.Amount), coins = fills.Sum(fill => fill.Coins);
        bool cancelled = order.CancelledAt <= time;
        bool complete = order.Complete(done);
        string unit = volumes[market].Label(order.Action.Unit);
        string size = $"{PlayerLadder.Compact(done)} / {PlayerLadder.Compact(order.Requested)} {unit}";
        string direction = order.Action.Side == PlayerSide.Buy ? "Лонг" : "Шорт";
        string limit = order.Action.Side == PlayerSide.Buy ? "Лимит покупки" : "Лимит продажи";
        decimal? average = coins > 0 ? (decimal)(fills.Sum(fill => (double)fill.Price * fill.Coins) / coins) : null;
        decimal? marker = order.Action.AtMarket ? average : order.Price;
        string state = cancelled ? "отменён" : complete ? "исполнен" : done > 0 ? "частично" : "ожидает";
        string text = order.Action.AtMarket ? $"{direction} · {size}" : $"{limit} · {state}";
        string detail = $"Симуляция · {PlayerPanel.ElapsedLabel(order.At)}\n{size}\n" +
            (average is { } px ? $"Средняя цена {PlayerLadder.Number(px)}" : $"Цена заявки {PlayerLadder.Number(order.Price)}");
        return new(text, detail, order.Action.Side, cancelled ? null : marker, !order.Action.AtMarket && !cancelled && !complete);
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
