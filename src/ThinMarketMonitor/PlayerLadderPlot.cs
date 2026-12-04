using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace ThinMarketMonitor;

internal sealed class PlayerLadderPlot : FrameworkElement
{
    internal const double RowHeight = 16;
    internal static readonly Brush[] TierColors = [Solid(227, 183, 89), Solid(195, 141, 222), Solid(93, 196, 198), Solid(242, 128, 110)];
    private static readonly Brush[] TierFills = [Solid(113, 87, 42), Solid(97, 63, 117), Solid(39, 93, 95), Solid(115, 58, 52)];
    private readonly Brush text = Terminal.Brush("Text"), muted = Terminal.Brush("Muted");
    private readonly Brush bid = Terminal.Brush("Rising"), ask = Terminal.Brush("Falling");
    private readonly Brush bidFill = Terminal.Brush("RequiredSurface"), askFill = Terminal.Brush("ExcludedSurface");
    private readonly Brush background = Terminal.Brush("Plot");
    private readonly Pen outline = new(Terminal.Brush("Outline"), 1);
    private readonly Pen rule = new(Terminal.Brush("GridLine"), 1);
    private readonly Pen tradeTrace = new(Solid(120, 122, 102), 1);
    private readonly Pen bestBidLine = new(Terminal.Brush("Rising"), 1), bestAskLine = new(Terminal.Brush("Falling"), 1);
    private readonly Pen pendingBid = new(Terminal.Brush("Rising"), 1) { DashStyle = DashStyles.Dash };
    private readonly Pen pendingAsk = new(Terminal.Brush("Falling"), 1) { DashStyle = DashStyles.Dash };
    private readonly Typeface face = new((FontFamily)Application.Current.FindResource("TerminalFont"), FontStyles.Normal,
        FontWeights.Normal, FontStretches.Normal);
    private readonly PlayerVolume volume;
    private readonly PlayerPriceGrid axis;
    private readonly PlayerGap[] tapeGaps;
    private readonly PlayerTapeSeries tape = new();
    private readonly Func<decimal, decimal> priceBucket;
    private readonly Func<long, long, bool> crossesGap;
    private readonly List<Bubble> bubbles = new(32);
    private readonly HashSet<(int X, decimal Low, decimal High, int Levels)> painted = [];
    private PriceRow[] rows = [];
    private bool validRows;
    private bool tapeDirty = true;
    private IEnumerable<PlayerTapeRow> trades = [];
    private long position;

    internal record struct Totals(double Coins, double Dollars, long? Orders, int Levels)
    {
        public void Add(PlayerLevel level, PlayerVolume volume)
        {
            Coins += volume.Coins(level.Price, level.Size);
            Dollars += volume.Dollars(level.Price, level.Size);
            Orders = Levels == 0 ? level.Orders : Orders + level.Orders;
            Levels++;
        }
    }

    private struct PriceRow
    {
        public Totals Ask;
        public Totals Bid;
    }

    private readonly record struct Bubble(PlayerTapeSeries.Tick Tick, Point Center, double RadiusX, double RadiusY, double Opacity);
    internal readonly record struct PriceHit(BookSide Side, decimal Lower, decimal Limit, Totals Volume);

    public PlayerLadderPlot(PlayerMarket source, decimal? tick, PlayerLadderSettings options, PlayerGap[]? tapeGaps = null)
    {
        volume = new(source);
        axis = new(source.Market.PriceTick, tick);
        priceBucket = axis.PriceBucket;
        crossesGap = CrossesGap;
        this.tapeGaps = tapeGaps ?? [];
        Options = options;
        ClipToBounds = true;
        Focusable = true;
        SizeChanged += (_, _) => RefreshGrid();
    }

    internal PlayerBookView? View { get; private set; }
    internal PlayerLadderSettings Options { get; private set; }
    internal PlayerSimMark? Mark { get; set; }
    internal decimal Step => axis.Step;
    internal decimal? Center => axis.Center;
    internal int VisiblePrintCount { get { ReadTape(); return tape.Ticks.Count(tick => !tick.Hidden); } }
    internal decimal? CatalogTick
    {
        set
        {
            if (axis.CatalogTick == value) return;
            axis.CatalogTick = value;
            RefreshGrid();
        }
    }
    internal int VisibleRows => Math.Max(1, (int)Math.Floor(ActualHeight / RowHeight));
    private double Top => Math.Floor((ActualHeight - VisibleRows * RowHeight) / 2);
    private double TapeWidth => Math.Floor(ActualWidth * (ActualWidth < 65 ? .25 : ActualWidth < 110 ? .30 : .43));
    private double VolumeWidth => Math.Floor((ActualWidth - TapeWidth) * (ActualWidth < 65 ? .24 : .49));
    internal bool OverTape(Point point) => point.X < TapeWidth;

    public void ShowBook(PlayerBookView? book, PlayerLadderSettings settings)
    {
        if (ReferenceEquals(View, book) && Options == settings) return;
        (View, Options) = (book, settings);
        RefreshGrid();
    }

    public void Pan(int rowsToMove)
    {
        axis.Scroll(rowsToMove);
        InvalidateRows();
    }

    public void CenterBook()
    {
        axis.Recenter(VisibleRows);
        InvalidateRows();
    }

    private void RefreshGrid()
    {
        axis.Show(View, Options, VisibleRows);
        InvalidateRows();
    }

    private void InvalidateRows()
    {
        validRows = false;
        tapeDirty = true;
        InvalidateVisual();
    }

    public void ShowTrades(IEnumerable<PlayerTapeRow> trades, long at)
    {
        (this.trades, position) = (trades, at);
        tapeDirty = true;
        InvalidateVisual();
    }

    private void ReadTape()
    {
        if (!tapeDirty) return;
        tapeDirty = false;
        tape.Read(trades, position, priceBucket, Options, volume, crossesGap);
    }

    public PriceHit? LevelAt(Point point)
    {
        if (OverTape(point) || View is not { BookIssue: null } || axis.Reference == null) return null;
        int row = (int)Math.Floor((point.Y - Top) / RowHeight);
        if (row < 0 || row >= VisibleRows || axis.RowPrice(row, VisibleRows) is not { } price) return null;
        ReadRows();
        var values = rows[row];
        BookSide side;
        if (values.Ask.Levels != 0 && values.Bid.Levels != 0)
            side = point.X < TapeWidth + VolumeWidth ? (point.X - TapeWidth < VolumeWidth / 2 ? BookSide.Ask : BookSide.Bid) :
                (point.Y - Top - row * RowHeight < RowHeight / 2 ? BookSide.Ask : BookSide.Bid);
        else if (values.Ask.Levels != 0) side = BookSide.Ask;
        else if (values.Bid.Levels != 0) side = BookSide.Bid;
        else side = axis.SideOf(price);
        return new(side, price, axis.LimitPrice(price, side), side == BookSide.Ask ? values.Ask : values.Bid);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight, tape = TapeWidth;
        bubbles.Clear();
        if (width <= 0 || height <= 0) return;
        dc.DrawRectangle(background, null, new(0, 0, width, height));
        dc.DrawLine(outline, new(tape + .5, 0), new(tape + .5, height));
        if (axis.Center == null) return;
        ReadRows();
        DrawBook(dc);
        if (Mark?.Position is { } open) DrawPosition(dc, open);
        if (Mark is { Pending: true, Price: { } marker } && PriceY(marker) is { } y)
        {
            var line = Mark.Side == PlayerSide.Buy ? pendingBid : pendingAsk;
            dc.DrawLine(line, new(tape + 1, y), new(width, y));
        }
        DrawTrades(dc);
    }

    private void DrawPosition(DrawingContext dc, PlayerSimPosition open)
    {
        double x = TapeWidth + 1, width = Math.Max(0, ActualWidth - x);
        double y = DisplayY(open.Entry);
        if (open.Exit is { } exit && open.Profit is { } pnl && pnl != 0)
        {
            double end = DisplayY(exit);
            if (end == y) end += exit > open.Entry ? -3 : 3;
            double top = Math.Clamp(Math.Min(y, end), 0, ActualHeight);
            double bottom = Math.Clamp(Math.Max(y, end), 0, ActualHeight);
            dc.PushOpacity(.19);
            dc.DrawRectangle(pnl > 0 ? bid : ask, null, new(x, top, width, bottom - top));
            dc.Pop();
        }
        if (y >= 0 && y <= ActualHeight)
            dc.DrawLine(open.Side == PlayerSide.Buy ? bestBidLine : bestAskLine, new(x, y), new(ActualWidth, y));
    }

    private void ReadRows()
    {
        if (validRows) return;
        validRows = true;
        int count = VisibleRows;
        if (rows.Length != count) rows = new PriceRow[count];
        else Array.Clear(rows);
        if (View is not { BookIssue: null } book || axis.Center == null) return;
        ReadSide(book.Asks, true);
        ReadSide(book.Bids, false);

        void ReadSide(PlayerLevel[] levels, bool asks)
        {
            int left = 0, right = levels.Length;
            while (left < right)
            {
                int middle = left + (right - left) / 2;
                double row = axis.DisplayRow(levels[middle].Price, count);
                bool before = asks ? row >= count : row < 0;
                if (before) left = middle + 1;
                else right = middle;
            }
            for (int i = left; i < levels.Length; i++)
            {
                var level = levels[i];
                double display = axis.DisplayRow(level.Price, count);
                if (asks ? display < 0 : display >= count) break;
                if (axis.RowOf(level.Price, count) is not { } row) continue;
                if (asks) rows[row].Ask.Add(level, volume);
                else rows[row].Bid.Add(level, volume);
            }
        }
    }

    private void DrawBook(DrawingContext dc)
    {
        double width = ActualWidth, tape = TapeWidth, cell = VolumeWidth;
        bool dollars = Options.Dollars && volume.CanShowDollars;
        double scale = volume.CanShowDollars && !Options.AutoVolume ? (double)Options.FullCell :
            rows.Select(row => Math.Max(ScaleValue(row.Ask), ScaleValue(row.Bid))).DefaultIfEmpty().Max();
        int? bestAsk = axis.BestAsk is { } a ? axis.RowOf(a, rows.Length) : null;
        int? bestBid = axis.BestBid is { } b ? axis.RowOf(b, rows.Length) : null;
        for (int i = 0; i < rows.Length; i++)
        {
            if (axis.RowPrice(i, rows.Length) is not { } price) continue;
            double y = Top + RowHeight * i;
            var row = rows[i];
            dc.DrawLine(rule, new(tape + 1, y + RowHeight - .5), new(width, y + RowHeight - .5));
            bool asks = row.Ask.Levels != 0, bids = row.Bid.Levels != 0;
            if (asks && bids)
            {
                DrawVolume(row.Ask, tape, cell / 2, y, askFill);
                DrawVolume(row.Bid, tape + cell / 2, cell / 2, y, bidFill);
            }
            else if (asks || bids)
                DrawVolume(asks ? row.Ask : row.Bid, tape, cell, y, asks ? askFill : bidFill);
            if (i == bestAsk)
                dc.DrawLine(bestAskLine, new(tape + .5, y + .5), new(width, y + .5));
            if (i == bestBid)
                dc.DrawLine(bestBidLine, new(tape + .5, y + RowHeight - .5), new(width, y + RowHeight - .5));
            Brush priceColor = asks == bids ? (asks ? text : muted) : asks ? ask : bid;
            Write(dc, PlayerLadder.Number(price), tape + cell + 2, y + 1,
                width - tape - cell - 4, priceColor, TextAlignment.Right);
        }

        double ScaleValue(Totals total) => volume.CanShowDollars ? total.Dollars : total.Coins;

        void DrawVolume(Totals total, double x, double width, double y, Brush fill)
        {
            if (width <= 3 || total.Coins < (double)Options.LevelCoinMinimum ||
                volume.CanShowDollars && total.Dollars < (double)Options.LevelMinimum) return;
            if (dollars && PlayerLadder.RoundDollars(total.Dollars) == 0) return;
            int tier = VolumeTier(total.Dollars);
            double bar = scale > 0 ? Math.Clamp(ScaleValue(total) / scale, 0, 1) * (width - 1) : 0;
            if (bar > 0) dc.DrawRectangle(tier < 0 ? fill : TierFills[tier], null,
                new(x + width - bar, y + 1, bar, RowHeight - 2));
            Write(dc, dollars ? PlayerLadder.WholeDollars(total.Dollars) : PlayerLadder.Compact(total.Coins), x + 1, y + 1, width - 3,
                tier < 0 ? text : TierColors[tier], TextAlignment.Right);
        }
    }

    private int VolumeTier(double amount)
    {
        if (Options.VolumeFour > 0 && amount >= (double)Options.VolumeFour) return 3;
        if (Options.VolumeThree > 0 && amount >= (double)Options.VolumeThree) return 2;
        if (Options.VolumeTwo > 0 && amount >= (double)Options.VolumeTwo) return 1;
        return Options.VolumeOne > 0 && amount >= (double)Options.VolumeOne ? 0 : -1;
    }

    private double? PriceY(decimal price) => axis.RowOf(price, VisibleRows) is { } row ? Top + (row + .5) * RowHeight : null;

    private double DisplayY(decimal price) => Top + (axis.DisplayRow(price, VisibleRows) + .5) * RowHeight;

    private void DrawTrades(DrawingContext dc)
    {
        double lane = TapeWidth, height = ActualHeight;
        ReadTape();
        if (tape.Ticks.Count == 0 || lane < 5 || height < 12) return;
        painted.Clear();
        double usdScale = Options.FullPrint > 0 ? (double)Options.FullPrint : 1_000;
        bool dollars = volume.CanShowDollars && volume.Unit(Options.TapeUnit) == PlayerAmountUnit.Dollars;
        int rows = VisibleRows;
        dc.PushClip(new RectangleGeometry(new(0, 0, lane, height)));
        DrawTradeTrace(dc, lane, rows);
        foreach (var tick in tape.Ticks)
        {
            if (tick.Hidden) continue;
            double topRow = axis.DisplayRow(tick.High, rows), bottomRow = axis.DisplayRow(tick.Low, rows);
            if (topRow >= rows || bottomRow < 0) continue;
            double age = (double)(position - tick.From) / PlayerState.TradeWindow;
            double right = PlayerTapeSeries.RightEdge(lane, age, Options.TapeMotion);
            if (right <= 0) continue;
            if (!painted.Add(((int)Math.Round(right), tick.Low, tick.High, tick.Levels))) continue;
            double rx = PlayerTapeSeries.Width(tick, RowHeight) / 2;
            double from = Math.Max(-rows, topRow), to = Math.Min(2 * rows, bottomRow);
            double ry = (to - from + 1) * RowHeight / 2;
            double centerY = Top + (from + to + 1) * RowHeight / 2;
            double ratio = Math.Clamp(volume.CanShowDollars ? tick.Dollars / usdScale : tick.Amount, 0, 1);
            double opacity = (.66 + .34 * Math.Sqrt(ratio)) * (1 - Math.Clamp(age, 0, 1) * .32);
            bubbles.Add(new(tick, new(right - rx, centerY), rx, ry, opacity));
        }
        for (int i = bubbles.Count - 1; i >= 0; i--)
        {
            var bubble = bubbles[i];
            var tick = bubble.Tick;
            Brush hue = tick.Row.Print.Side == PlayerSide.Buy ? bid : tick.Row.Print.Side == PlayerSide.Sell ? ask : muted;
            bool large = (Options.LargeTradeFrom > 0 || Options.LargeTradeTo > 0) &&
                tick.Amount >= (double)Options.LargeTradeFrom && (Options.LargeTradeTo == 0 || tick.Amount <= (double)Options.LargeTradeTo);
            dc.PushOpacity(bubble.Opacity);
            dc.DrawEllipse(hue, large ? new Pen(TierColors[0], 2) : outline, bubble.Center, bubble.RadiusX, bubble.RadiusY);
            string label = dollars && tick.Amount < 1000 ? PlayerLadder.WholeDollars(tick.Amount) :
                bubble.RadiusX > 9 ? PlayerLadder.Compact(tick.Amount) : ShortPrint(tick.Amount);
            if (label.Length * 4 <= bubble.RadiusX * 2)
                Write(dc, label, bubble.Center.X - bubble.RadiusX, bubble.Center.Y - 6, bubble.RadiusX * 2,
                    background, TextAlignment.Center, 9);
            dc.Pop();
        }
        dc.Pop();
    }

    private void DrawTradeTrace(DrawingContext dc, double lane, int rows)
    {
        if (tape.Trace.Count == 0) return;
        var trace = new StreamGeometry();
        using (var path = trace.Open())
        {
            long? newer = null;
            foreach (var sample in tape.Trace)
            {
                var trade = sample.Row;
                long at = sample.Visible?.From ?? trade.At;
                double age = (double)(position - at) / PlayerState.TradeWindow;
                double x = PlayerTapeSeries.RightEdge(lane, age, Options.TapeMotion);
                double row = Math.Clamp(axis.DisplayRow(trade.Print.Price, rows), -rows, rows * 2);
                if (sample.Visible is { } tick)
                {
                    x -= PlayerTapeSeries.Width(tick, RowHeight) / 2;
                    double high = Math.Clamp(axis.DisplayRow(tick.High, rows), -rows, rows * 2);
                    double low = Math.Clamp(axis.DisplayRow(tick.Low, rows), -rows, rows * 2);
                    row = (high + low) / 2;
                }
                var point = new Point(x, Top + (row + .5) * RowHeight);
                if (newer is not { } time || CrossesGap(trade.At, time))
                {
                    path.BeginFigure(point, isFilled: false, isClosed: false);
                    dc.DrawEllipse(tradeTrace.Brush, null, point, .6, .6);
                }
                else path.LineTo(point, isStroked: true, isSmoothJoin: true);
                newer = at;
            }
        }
        dc.DrawGeometry(null, tradeTrace, trace);
    }

    private bool CrossesGap(long older, long newer)
    {
        int gap = LastGapBefore(newer);
        return gap >= 0 && tapeGaps[gap].To > older;
    }

    private int LastGapBefore(long time)
    {
        int left = 0, right = tapeGaps.Length;
        while (left < right)
        {
            int mid = left + (right - left) / 2;
            if (tapeGaps[mid].From < time) left = mid + 1;
            else right = mid;
        }
        return left - 1;
    }

    private static string ShortPrint(double value)
    {
        if (value >= 10 && value < 1000) return value.ToString("0", CultureInfo.InvariantCulture);
        return PlayerLadder.Compact(value);
    }

    private void Write(DrawingContext dc, string label, double x, double y, double width, Brush color,
        TextAlignment alignment, double fontSize = 11)
    {
        if (width < 2) return;
        double size = Math.Clamp(width / Math.Max(1, label.Length * .62), 7, fontSize);
        var value = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size,
            color, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        { MaxTextWidth = width, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis, TextAlignment = alignment };
        dc.DrawText(value, new(x, y + (fontSize - size) / 2));
    }

    private static Brush Solid(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }
}
