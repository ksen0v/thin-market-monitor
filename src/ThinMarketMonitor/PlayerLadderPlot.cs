using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace ThinMarketMonitor;

internal sealed class PlayerLadderPlot(PlayerMarket source, PlayerLadderSettings options) : FrameworkElement
{
    private const double RowHeight = 16;
    private const double SpreadHeight = 20;
    private const int BubbleLimit = 20;
    internal static readonly Brush TierOne = Solid(227, 183, 89), TierTwo = Solid(195, 141, 222);
    private static readonly Brush TierOneFill = Solid(113, 87, 42), TierTwoFill = Solid(97, 63, 117);
    private readonly Brush text = Terminal.Brush("Text"), muted = Terminal.Brush("Muted");
    private readonly Brush bid = Terminal.Brush("Rising"), ask = Terminal.Brush("Falling");
    private readonly Brush bidFill = Terminal.Brush("RequiredSurface"), askFill = Terminal.Brush("ExcludedSurface");
    private readonly Brush plot = Terminal.Brush("Plot"), surface = Terminal.Brush("Surface");
    private readonly Pen outline = new(Terminal.Brush("Outline"), 1);
    private readonly Pen grid = new(Terminal.Brush("GridLine"), 1);
    private readonly Typeface face = new((FontFamily)Application.Current.FindResource("TerminalFont"), FontStyles.Normal,
        FontWeights.Normal, FontStretches.Normal);
    private readonly PlayerVolume volume = new(source);
    private readonly List<PlayerTapeRow> recent = new(BubbleLimit);
    private readonly List<Bubble> bubbles = new(BubbleLimit);
    private long position;

    internal readonly record struct Level(decimal Near, decimal Far, double Coins, double Dollars, long? Orders);
    private readonly record struct Bubble(PlayerTapeRow Row, Point Center, double Radius, double Display, double Opacity);

    public PlayerBookView? View { get; set; }
    public PlayerLadderSettings Options { get; set; } = options;
    public PlayerSimMark? Mark { get; set; }
    public int Offset { get; set; }
    public int VisibleRows => Math.Max(1, (int)((ActualHeight - SpreadHeight) / (2 * RowHeight)));
    public int RowCount => View == null ? 0 : Math.Max(Groups(View.Bids), Groups(View.Asks));
    internal int VisiblePrintCount => recent.Count;
    private double Mid => Math.Floor((ActualHeight - SpreadHeight) / 2);
    private double TapeWidth => Math.Floor(ActualWidth * .43);
    private bool Dollars => Options.Dollars && volume.CanShowDollars;
    private int Groups(PlayerLevel[] side) => (side.Length + Options.Group - 1) / Options.Group;
    private decimal Near(PlayerLevel[] side, int row) => side[row * Options.Group].Price;
    private decimal Far(PlayerLevel[] side, int row) => side[Math.Min(side.Length, (row + 1) * Options.Group) - 1].Price;

    public void ShowTrades(IEnumerable<PlayerTapeRow> rows, long at)
    {
        position = at;
        recent.Clear();
        foreach (var row in rows)
        {
            long age = at - row.At;
            if (age >= PlayerState.TradeWindow) break;
            if (age < 0 || !volume.Retain(row.Print, Options.TradeMinimum)) continue;
            recent.Add(row);
            if (recent.Count == BubbleLimit) break;
        }
    }

    public (BookSide Side, Level Level)? LevelAt(Point point)
    {
        if (point.X < TapeWidth || View is not { BookIssue: null } book) return null;
        double y = point.Y;
        if (y < Mid)
        {
            int row = (int)Math.Ceiling((Mid - y) / RowHeight) - 1;
            if (row >= 0 && row < VisibleRows && row + Offset < Groups(book.Asks)) return (BookSide.Ask, Read(book.Asks, row + Offset));
        }
        else if (y >= Mid + SpreadHeight)
        {
            int row = (int)((y - Mid - SpreadHeight) / RowHeight);
            if (row < VisibleRows && row + Offset < Groups(book.Bids)) return (BookSide.Bid, Read(book.Bids, row + Offset));
        }
        return null;
    }

    public PlayerTapeRow? TradeAt(Point point)
    {
        foreach (var bubble in bubbles)
            if ((bubble.Center - point).LengthSquared <= bubble.Radius * bubble.Radius) return bubble.Row;
        return null;
    }

    private Level Read(PlayerLevel[] side, int row)
    {
        int start = row * Options.Group, end = Math.Min(side.Length, start + Options.Group);
        double coins = 0, dollars = 0;
        long? orders = 0;
        for (int i = start; i < end; i++)
        {
            var level = side[i];
            coins += volume.Coins(level.Price, level.Size);
            dollars += volume.Dollars(level.Price, level.Size);
            orders += level.Orders;
        }
        return new(side[start].Price, side[end - 1].Price, coins, dollars, orders);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight, mid = Mid, tape = TapeWidth;
        bubbles.Clear();
        if (width <= 0 || mid < 0) return;
        dc.DrawRectangle(plot, null, new(0, 0, width, height));
        dc.DrawLine(outline, new(tape + .5, 0), new(tape + .5, height));
        if (View is not { } book) return;
        if (book.BookIssue is { } problem)
            Write(dc, problem, tape + 4, mid + 3, width - tape - 8, ask, TextAlignment.Center);
        else DrawBook(dc, book);

        if (Mark is { Price: { } marker } && PriceY(marker, book) is { } markerY)
        {
            var line = new Pen(Mark.Side == PlayerSide.Buy ? bid : ask, 1)
            {
                DashStyle = Mark.Pending ? DashStyles.Dash : DashStyles.Dot
            };
            dc.DrawLine(line, new(tape + 1, markerY), new(width, markerY));
        }
        DrawTrades(dc, book);
    }

    private void DrawBook(DrawingContext dc, PlayerBookView book)
    {
        double width = ActualWidth, mid = Mid, tape = TapeWidth;
        int count = VisibleRows;
        int asks = Groups(book.Asks), bids = Groups(book.Bids);
        double full = (double)Options.FullCell, maximum = 0;
        if (!volume.CanShowDollars)
            for (int i = Offset; i < Offset + count; i++)
            {
                if (i < asks) maximum = Math.Max(maximum, Read(book.Asks, i).Coins);
                if (i < bids) maximum = Math.Max(maximum, Read(book.Bids, i).Coins);
            }

        for (int i = 0; i < count; i++)
        {
            int index = i + Offset;
            if (index < asks) DrawLevel(Read(book.Asks, index), mid - (i + 1) * RowHeight, ask, askFill, i == 0 && Offset == 0);
            if (index < bids) DrawLevel(Read(book.Bids, index), mid + SpreadHeight + i * RowHeight, bid, bidFill, i == 0 && Offset == 0);
        }
        dc.DrawRectangle(surface, null, new(0, mid, width, SpreadHeight));
        dc.DrawLine(outline, new(0, mid + .5), new(width, mid + .5));
        dc.DrawLine(outline, new(0, mid + SpreadHeight - .5), new(width, mid + SpreadHeight - .5));
        dc.DrawLine(outline, new(tape + .5, mid), new(tape + .5, mid + SpreadHeight));
        string spread = book.Asks.Length != 0 && book.Bids.Length != 0
            ? PlayerLadder.Number(book.Asks[0].Price - book.Bids[0].Price) : "Одна сторона пуста";
        if (Offset > 0) spread += $"  ·  +{Offset}";
        Write(dc, "Спред", 6, mid + 3, tape - 12, muted);
        Write(dc, spread, tape + 5, mid + 3, width - tape - 10, text, TextAlignment.Right);

        void DrawLevel(Level level, double y, Brush color, Brush fill, bool top)
        {
            double cell = width * .30;
            bool showVolume = (volume.CanShowDollars ? level.Dollars : level.Coins) >= (double)Options.LevelMinimum;
            double portion = volume.CanShowDollars ? level.Dollars / full : maximum > 0 ? level.Coins / maximum : 0;
            double bar = Math.Clamp(portion, 0, 1) * (cell - 2);
            int tier = volume.CanShowDollars ?
                Options.VolumeTwo > 0 && level.Dollars >= (double)Options.VolumeTwo ? 2 :
                Options.VolumeOne > 0 && level.Dollars >= (double)Options.VolumeOne ? 1 : 0 : 0;
            dc.DrawLine(grid, new(tape + 1, y + RowHeight - .5), new(width, y + RowHeight - .5));
            if (showVolume && bar > 0)
                dc.DrawRectangle(tier == 2 ? TierTwoFill : tier == 1 ? TierOneFill : fill,
                    null, new(tape + cell - bar, y + 1, bar, RowHeight - 2));
            if (top) dc.DrawRectangle(null, new Pen(color, .6), new(tape + .5, y + .5, width - tape - 1, RowHeight - 1));
            double shown = Dollars ? level.Dollars : level.Coins;
            if (showVolume)
                Write(dc, PlayerLadder.Compact(shown), tape + 4, y + 1, cell - 8,
                    tier == 2 ? TierTwo : tier == 1 ? TierOne : text, TextAlignment.Right);
            Write(dc, PlayerLadder.Number(level.Near), tape + cell + 2, y + 1, width - tape - cell - 6, color, TextAlignment.Right);
        }
    }

    private void DrawTrades(DrawingContext dc, PlayerBookView book)
    {
        double tape = TapeWidth, height = ActualHeight;
        if (recent.Count == 0 || tape < 30 || height < 30) return;
        double max = recent.Max(row => Display(row.Print));
        if (max <= 0) return;
        foreach (var row in recent)
        {
            if (PriceY(row.Print.Price, book) is not { } y) continue;
            double shown = Display(row.Print);
            double age = (double)(position - row.At) / PlayerState.TradeWindow;
            double radius = Math.Min(6 + 13 * Math.Pow(shown / max, .3), (height - 2) / 2);
            y = Math.Clamp(y, radius + 1, height - radius - 1);
            double x = tape - radius - 4 - age * (tape - radius * 2 - 9);
            foreach (var other in bubbles)
            {
                double gap = other.Radius + radius + 1;
                double dy = y - other.Center.Y;
                if (Math.Abs(dy) >= gap) continue;
                double dx = Math.Sqrt(gap * gap - dy * dy);
                if (Math.Abs(x - other.Center.X) < dx) x = other.Center.X - dx;
            }
            if (x < radius + 2) continue;
            bubbles.Add(new(row, new(x, y), radius, shown, 1 - age * .43));
        }

        dc.PushClip(new RectangleGeometry(new(0, 0, tape, height)));
        for (int i = bubbles.Count - 1; i >= 0; i--)
        {
            var bubble = bubbles[i];
            Brush hue = bubble.Row.Print.Side == PlayerSide.Buy ? bid : bubble.Row.Print.Side == PlayerSide.Sell ? ask : muted;
            dc.PushOpacity(bubble.Opacity);
            dc.DrawEllipse(hue, outline, bubble.Center, bubble.Radius, bubble.Radius);
            if (bubble.Radius >= 10)
                Write(dc, PlayerLadder.Compact(bubble.Display), bubble.Center.X - bubble.Radius, bubble.Center.Y - 6,
                    bubble.Radius * 2, plot, TextAlignment.Center, 9);
            dc.Pop();
        }
        dc.Pop();
    }

    private double Display(PlayerPrint trade) => Dollars ? volume.Dollars(trade.Price, trade.Size) : volume.Coins(trade.Price, trade.Size);

    private double? PriceY(decimal price, PlayerBookView book)
    {
        if (book.BookIssue != null || book.Bids.Length + book.Asks.Length == 0) return Mid + SpreadHeight / 2;
        decimal? bestBid = book.Bids.Length > 0 ? book.Bids[0].Price : null;
        decimal? bestAsk = book.Asks.Length > 0 ? book.Asks[0].Price : null;
        if (bestBid is { } b && bestAsk is { } a && price > b && price < a)
            return Offset != 0 ? null : Mid + SpreadHeight * (double)((a - price) / (a - b));
        bool asks = bestBid == null || bestAsk != null && price > bestBid;
        var side = asks ? book.Asks : book.Bids;
        int first = Offset, last = Math.Min(Groups(side), first + VisibleRows) - 1;
        if (last < first) return Offset == 0 ? Mid + SpreadHeight / 2 : null;
        int left = first, right = last + 1;
        while (left < right)
        {
            int middle = left + (right - left) / 2;
            if (asks ? Near(side, middle) <= price : Near(side, middle) >= price) left = middle + 1;
            else right = middle;
        }
        if (left == first && Offset != 0) return null;
        int index = Math.Clamp(left - 1, first, last);
        double row = index - Offset + .5;
        if (left > first && (asks ? price > Far(side, index) : price < Far(side, index)))
        {
            if (index < last)
            {
                decimal from = Far(side, index), to = Near(side, index + 1);
                row += (double)((price - from) / (to - from));
            }
            else row += .44;
        }
        return asks ? Mid - row * RowHeight : Mid + SpreadHeight + row * RowHeight;
    }

    private void Write(DrawingContext dc, string label, double x, double y, double width, Brush color,
        TextAlignment alignment = TextAlignment.Left, double fontSize = 11)
    {
        if (width <= 0) return;
        var value = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, fontSize,
            color, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        { MaxTextWidth = width, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis, TextAlignment = alignment };
        dc.DrawText(value, new(x, y));
    }

    private static Brush Solid(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }
}
