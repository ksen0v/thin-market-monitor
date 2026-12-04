namespace ThinMarketMonitor;

internal enum PlayerBookMode { TopLevels, SeededDepth, FullDepth, RepeatedSnapshots }
internal enum PlayerSide { Unknown, Buy, Sell }
internal enum PlayerEventKind
{
    BookSnapshot = 1, BookDelta, BookGap, Prints, TradeReady, TradeGap, OrderSnapshot, OrderGap
}
internal enum PlayerFeed { Book, Trades, Orders }

internal sealed record PlayerMarket(Market Market, int Depth, PlayerBookMode BookMode, string Detail, string Quantity,
    string Prints, bool OrderSnapshots = false);
internal readonly record struct PlayerLevel(decimal Price, decimal Size, int? Orders = null);
internal sealed record PlayerOrder(string Id, BookSide Side, decimal Price, decimal Size);
internal sealed record PlayerPrint(decimal Price, decimal Size, long ExchangeTime, PlayerSide Side, string? Id = null,
    int? Count = null, string? BidOrder = null, string? AskOrder = null, bool Liquidation = false,
    string? FirstExecution = null, string? LastExecution = null, long? Sequence = null, bool Rpi = false);
internal sealed record PlayerEvent(PlayerEventKind Kind, int Market = 0, long At = 0, long? ExchangeTime = null,
    long? Sequence = null, long? FirstSequence = null, long? PreviousSequence = null,
    PlayerLevel[]? Bids = null, PlayerLevel[]? Asks = null, PlayerPrint[]? Prints = null, string? Note = null,
    PlayerOrder[]? Orders = null, long? CrossSequence = null);

internal sealed record PlayerRecordingInfo(Guid Id, string Asset, DateTimeOffset Started, PlayerMarket[] Markets);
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
    private decimal? bidBoundary, askBoundary;
    private PlayerBookView? cached;
    private string? bookIssue = "Ожидание снимка";
    private string? tradeIssue = "Подключение ленты";
    private string? orderIssue;
    private PlayerOrder[]? orders;
    private long ordersAt;

    public PlayerBook(PlayerMarket source)
    {
        Source = source;
        if (source.OrderSnapshots) orderIssue = "Ожидание снимка заявок";
    }

    public PlayerMarket Source { get; }
    public bool BookReady => bookIssue == null;
    public IEnumerable<PlayerLevel> Best(BookSide side, int count) =>
        (side == BookSide.Ask ? asks : bids).Take(count);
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

    public void Apply(PlayerEvent entry)
    {
        cached = null;
        switch (entry.Kind)
        {
            case PlayerEventKind.BookSnapshot:
                bids.Clear();
                asks.Clear();
                bidBoundary = askBoundary = null;
                bookIssue = null;
                Update(entry);
                // Beyond a limited REST seed, unchanged levels are unknown. Still journal every delta.
                if (Source.BookMode == PlayerBookMode.SeededDepth)
                {
                    if (bids.Count == Source.Depth) bidBoundary = bids.Max.Price;
                    if (asks.Count == Source.Depth) askBoundary = asks.Max.Price;
                }
                break;
            case PlayerEventKind.BookDelta when BookReady:
                Update(entry);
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

    private void Update(PlayerEvent entry)
    {
        foreach (var level in entry.Bids!)
            if (bidBoundary == null || level.Price >= bidBoundary) Put(bids, level);
        foreach (var level in entry.Asks!)
            if (askBoundary == null || level.Price <= askBoundary) Put(asks, level);
        if (Source.BookMode != PlayerBookMode.TopLevels) return;
        while (bids.Count > Source.Depth) bids.Remove(bids.Max);
        while (asks.Count > Source.Depth) asks.Remove(asks.Max);
    }

    private static void Put(SortedSet<PlayerLevel> side, PlayerLevel level)
    {
        side.Remove(level);
        if (level.Size > 0) side.Add(level);
    }
}

internal sealed class PlayerState(PlayerMarket[] markets)
{
    public const int TapeSize = 160;
    private readonly PlayerBook[] books = markets.Select(m => new PlayerBook(m)).ToArray();
    private readonly Queue<PlayerTapeRow> tape = new(TapeSize);

    public PlayerFrame Frame() => new(books.Select(book => book.View()).ToArray(), tape.Reverse().ToArray());

    public void Restore(PlayerFrame frame)
    {
        for (int i = 0; i < books.Length; i++) books[i].Restore(frame.Books[i]);
        tape.Clear();
        foreach (var row in frame.Tape.Reverse()) tape.Enqueue(row);
    }

    public void Apply(PlayerEvent entry)
    {
        if (entry.Kind != PlayerEventKind.Prints)
        {
            books[entry.Market].Apply(entry);
            return;
        }
        foreach (var print in entry.Prints!)
        {
            if (tape.Count == TapeSize) tape.Dequeue();
            tape.Enqueue(new(entry.Market, entry.At, print));
        }
    }
}
