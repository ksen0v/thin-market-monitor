namespace ThinMarketMonitor;

internal enum PlayerBookMode { TopLevels, SeededDepth, FullDepth, RepeatedSnapshots }
internal enum PlayerSide { Unknown, Buy, Sell }
internal enum PlayerEventKind
{
    BookSnapshot = 1, BookDelta, BookGap, Prints, TradeReady, TradeGap, OrderSnapshot, OrderGap
}
internal enum PlayerFeed { Book, Trades, Orders }

internal sealed record PlayerMarket(Market Market, int Depth, PlayerBookMode BookMode, string Detail, string Quantity,
    string Prints, bool OrderSnapshots = false, decimal TradeMinimum = 0);
internal readonly record struct PlayerLevel(decimal Price, decimal Size, int? Orders = null);
internal sealed record PlayerOrder(string Id, BookSide Side, decimal Price, decimal Size);
internal sealed record PlayerPrint(decimal Price, decimal Size, long ExchangeTime, PlayerSide Side, string? Id = null,
    int? Count = null, string? BidOrder = null, string? AskOrder = null, bool Liquidation = false,
    string? FirstExecution = null, string? LastExecution = null, long? Sequence = null, bool Rpi = false);
internal sealed record PlayerEvent(PlayerEventKind Kind, int Market = 0, long At = 0, long? ExchangeTime = null,
    long? Sequence = null, long? FirstSequence = null, long? PreviousSequence = null,
    PlayerLevel[]? Bids = null, PlayerLevel[]? Asks = null, PlayerPrint[]? Prints = null, string? Note = null,
    PlayerOrder[]? Orders = null, long? CrossSequence = null);

internal sealed record PlayerRecordingInfo(Guid Id, string Asset, DateTimeOffset Started, PlayerMarket[] Markets,
    decimal? DepthPercent = null);
internal sealed record PlayerGap(int Market, PlayerFeed Feed, long From, long To, string Reason);
internal sealed record PlayerTapeRow(int Market, long At, PlayerPrint Print);
internal sealed record PlayerBookView(PlayerLevel[] Bids, PlayerLevel[] Asks, string? BookIssue, string? TradeIssue,
    decimal? BidBoundary = null, decimal? AskBoundary = null, PlayerOrder[]? Orders = null, long OrdersAt = 0,
    string? OrderIssue = null);
internal sealed record PlayerFrame(PlayerBookView[] Books, PlayerTapeRow[] Tape);

// Each side is sorted best-first. Updating/removing a price and trimming the far edge are logarithmic.
internal sealed class PlayerBook
{
    private static readonly IComparer<PlayerLevel> Descending =
        Comparer<PlayerLevel>.Create((a, b) => b.Price.CompareTo(a.Price));
    private static readonly IComparer<PlayerLevel> Ascending =
        Comparer<PlayerLevel>.Create((a, b) => a.Price.CompareTo(b.Price));
    private readonly SortedSet<PlayerLevel> bids = new(Descending);
    private readonly SortedSet<PlayerLevel> asks = new(Ascending);
    private readonly PlayerBookMode mode;
    private decimal? bidBoundary, askBoundary;
    private PlayerBookView? cached;
    private string? bookIssue = "Ожидание снимка";
    private string? tradeIssue = "Подключение ленты";
    private string? orderIssue;
    private PlayerOrder[]? orders;
    private long ordersAt;

    public PlayerBook(PlayerMarket source, bool projected = false)
    {
        Source = source;
        mode = projected ? PlayerBookMode.FullDepth : source.BookMode;
        if (source.OrderSnapshots) orderIssue = "Ожидание снимка заявок";
    }

    public PlayerMarket Source { get; }
    public bool BookReady => bookIssue == null;
    public IEnumerable<PlayerLevel> Best(BookSide side, int count) =>
        (side == BookSide.Ask ? asks : bids).Take(count);
    public decimal? BestPrice(BookSide side)
    {
        var levels = side == BookSide.Bid ? bids : asks;
        return levels.Count == 0 ? null : levels.Min.Price;
    }

    public IEnumerable<PlayerLevel> Between(BookSide side, decimal min, decimal max) => side == BookSide.Bid
        ? bids.GetViewBetween(new(max, 0), new(min, 0))
        : asks.GetViewBetween(new(min, 0), new(max, 0));
    public PlayerBookView View() => cached ??= new(bids.ToArray(), asks.ToArray(), bookIssue, tradeIssue,
        bidBoundary, askBoundary, orders, ordersAt, orderIssue);

    public void Restore(PlayerBookView view)
    {
        bids.Clear();
        asks.Clear();
        bids.UnionWith(view.Bids);
        asks.UnionWith(view.Asks);
        (bookIssue, tradeIssue, bidBoundary, askBoundary, orders, ordersAt, orderIssue) =
            (view.BookIssue, view.TradeIssue, view.BidBoundary, view.AskBoundary, view.Orders, view.OrdersAt, view.OrderIssue);
        cached = view;
    }

    public void Apply(PlayerEvent entry, Action<BookSide, PlayerLevel>? changed = null)
    {
        cached = null;
        switch (entry.Kind)
        {
            case PlayerEventKind.BookSnapshot:
                bids.Clear();
                asks.Clear();
                bidBoundary = askBoundary = null;
                bookIssue = null;
                Update(entry, null);
                // Beyond a limited REST seed, unchanged levels are unknown.
                if (mode == PlayerBookMode.SeededDepth)
                {
                    if (bids.Count == Source.Depth) bidBoundary = bids.Max.Price;
                    if (asks.Count == Source.Depth) askBoundary = asks.Max.Price;
                }
                break;
            case PlayerEventKind.BookDelta when BookReady:
                Update(entry, changed);
                break;
            case PlayerEventKind.BookGap:
                (bookIssue, bidBoundary, askBoundary) = (entry.Note ?? "Разрыв стакана", null, null);
                bids.Clear();
                asks.Clear();
                break;
            case PlayerEventKind.TradeReady:
                tradeIssue = null;
                break;
            case PlayerEventKind.TradeGap:
                tradeIssue = entry.Note ?? "Разрыв ленты";
                break;
            case PlayerEventKind.OrderSnapshot:
                (orders, ordersAt, orderIssue) = (entry.Orders, entry.At, null);
                break;
            case PlayerEventKind.OrderGap:
                (orders, orderIssue) = (null, entry.Note ?? "Снимки заявок недоступны");
                break;
        }
    }

    private void Update(PlayerEvent entry, Action<BookSide, PlayerLevel>? changed)
    {
        UpdateSide(bids, BookSide.Bid, entry.Bids!, bidBoundary);
        UpdateSide(asks, BookSide.Ask, entry.Asks!, askBoundary);

        void UpdateSide(SortedSet<PlayerLevel> levels, BookSide side, PlayerLevel[] updates, decimal? boundary)
        {
            foreach (var level in updates)
            {
                if (boundary != null && (side == BookSide.Bid ? level.Price < boundary : level.Price > boundary)) continue;
                bool existed = levels.Remove(level);
                if (level.Size > 0) levels.Add(level);
                if (existed || level.Size > 0) changed?.Invoke(side, level);
            }
            if (mode != PlayerBookMode.TopLevels) return;
            while (levels.Count > Source.Depth)
            {
                var removed = levels.Max;
                levels.Remove(removed);
                changed?.Invoke(side, new(removed.Price, 0));
            }
        }
    }
}

internal sealed class PlayerState(PlayerMarket[] markets, bool projected = false)
{
    internal const long TradeWindow = 6_000_000;
    private const int RecentTradesPerMarket = 512;
    private readonly PlayerBook[] books = markets.Select(m => new PlayerBook(m, projected)).ToArray();
    private readonly Queue<LinkedListNode<PlayerTapeRow>>[] marketTrades = markets
        .Select(_ => new Queue<LinkedListNode<PlayerTapeRow>>()).ToArray();
    private readonly LinkedList<PlayerTapeRow> tape = new();

    public PlayerBook Book(int market) => books[market];
    public PlayerFrame Frame() => new(books.Select(book => book.View()).ToArray(), tape.Reverse().ToArray());

    public void Restore(PlayerFrame frame)
    {
        for (int i = 0; i < books.Length; i++) books[i].Restore(frame.Books[i]);
        tape.Clear();
        foreach (var trades in marketTrades) trades.Clear();
        foreach (var row in frame.Tape.Reverse()) AddTrade(row);
    }

    public void Apply(PlayerEvent entry)
    {
        while (tape.First is { Value: var oldest } && oldest.At <= entry.At - TradeWindow)
        {
            marketTrades[oldest.Market].Dequeue();
            tape.RemoveFirst();
        }
        if (entry.Kind != PlayerEventKind.Prints)
        {
            books[entry.Market].Apply(entry);
            return;
        }
        foreach (var print in entry.Prints!) AddTrade(new(entry.Market, entry.At, print));
    }

    private void AddTrade(PlayerTapeRow row)
    {
        var trades = marketTrades[row.Market];
        if (trades.Count == RecentTradesPerMarket) tape.Remove(trades.Dequeue());
        trades.Enqueue(tape.AddLast(row));
    }
}
