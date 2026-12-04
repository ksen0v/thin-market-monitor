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
    private readonly Pen hiddenTrace = new(Solid(120, 122, 102), 1);
    private readonly Pen bestBidLine = new(Terminal.Brush("Rising"), 1), bestAskLine = new(Terminal.Brush("Falling"), 1);
    private readonly Typeface face = new((FontFamily)Application.Current.FindResource("TerminalFont"), FontStyles.Normal,
        FontWeights.Normal, FontStretches.Normal);
    private readonly PlayerVolume volume;
    private readonly PlayerPriceGrid axis;
    private readonly PlayerGap[] tapeGaps;
    private readonly PlayerTapeSeries tape = new();
    private readonly List<Bubble> bubbles = new(32);
    private readonly HashSet<(int X, decimal Low, decimal High, int Levels)> painted = [];
    private PriceRow[] rows = [];
    private bool validRows;
    private int digits;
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
    internal int VisiblePrintCount => tape.Ticks.Count(tick => !tick.Hidden);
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
        decimal previous = axis.Step;
        axis.Show(View, Options, VisibleRows);
        if (axis.Step != previous && axis.Step > 0)
        {
            string step = PlayerLadder.Number(axis.Step);
            int dot = step.IndexOf('.');
            digits = dot >= 0 ? step.Length - dot - 1 : 0;
        }
        InvalidateRows();
    }

    private void InvalidateRows()
    {
        validRows = false;
        InvalidateVisual();
    }

    public void ShowTrades(IEnumerable<PlayerTapeRow> trades, long at)
    {
        position = at;
        tape.Read(trades, at, axis.Step, Options, volume);
        InvalidateVisual();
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

    public PlayerTapeSeries.Tick? TradeAt(Point point)
    {
        foreach (var bubble in bubbles)
        {
            double x = (bubble.Center.X - point.X) / bubble.RadiusX, y = (bubble.Center.Y - point.Y) / bubble.RadiusY;
            if (x * x + y * y <= 1) return bubble.Tick;
        }
        return null;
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

        if (Mark is { Price: { } marker } && PriceY(marker) is { } y)
        {
            var line = new Pen(Mark.Side == PlayerSide.Buy ? bid : ask, 1)
            {
                DashStyle = Mark.Pending ? DashStyles.Dash : DashStyles.Dot
            };
            dc.DrawLine(line, new(tape + 1, y), new(width, y));
        }
        DrawTrades(dc);
    }

    private void ReadRows()
    {
        if (validRows) return;
        validRows = true;
        int count = VisibleRows;
        if (rows.Length != count) rows = new PriceRow[count];
        else Array.Clear(rows);
        if (View is not { BookIssue: null } book || axis.Center == null) return;
        decimal upper = axis.RowPrice(0, count) ?? decimal.MaxValue;
        decimal lower = axis.RowPrice(count - 1, count) ?? 0;
        ReadSide(book.Asks, true);
        ReadSide(book.Bids, false);

        void ReadSide(PlayerLevel[] levels, bool asks)
        {
            int left = 0, right = levels.Length;
            while (left < right)
            {
                int middle = left + (right - left) / 2;
                decimal price = levels[middle].Price;
                bool before = asks ? price < lower : price > upper && price - upper >= axis.Step;
                if (before) left = middle + 1;
                else right = middle;
            }
            for (int i = left; i < levels.Length; i++)
            {
                var level = levels[i];
                if (asks ? level.Price > upper && level.Price - upper >= axis.Step : level.Price < lower) break;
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
            Write(dc, price.ToString($"F{digits}", CultureInfo.InvariantCulture), tape + cell + 2, y + 1,
                width - tape - cell - 4, priceColor, TextAlignment.Right);
        }

        double ScaleValue(Totals total) => volume.CanShowDollars ? total.Dollars : total.Coins;

        void DrawVolume(Totals total, double x, double width, double y, Brush fill)
        {
            if (width <= 3 || total.Coins < (double)Options.LevelCoinMinimum ||
                volume.CanShowDollars && total.Dollars < (double)Options.LevelMinimum) return;
            int tier = VolumeTier(total.Dollars);
            double bar = scale > 0 ? Math.Clamp(ScaleValue(total) / scale, 0, 1) * (width - 1) : 0;
            if (bar > 0) dc.DrawRectangle(tier < 0 ? fill : TierFills[tier], null,
                new(x + width - bar, y + 1, bar, RowHeight - 2));
            Write(dc, PlayerLadder.Compact(dollars ? total.Dollars : total.Coins), x + 1, y + 1, width - 3,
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

    private void DrawTrades(DrawingContext dc)
    {
        double lane = TapeWidth, height = ActualHeight;
        if (tape.Ticks.Count == 0 || lane < 5 || height < 12) return;
        painted.Clear();
        double usdScale = Options.FullPrint > 0 ? (double)Options.FullPrint : 1_000;
        int rows = VisibleRows;
        dc.PushClip(new RectangleGeometry(new(0, 0, lane, height)));
        DrawHiddenTrace(dc, lane, rows);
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
            string label = bubble.RadiusX > 9 ? PlayerLadder.Compact(tick.Amount) : ShortPrint(tick.Amount);
            if (label.Length * 4 <= bubble.RadiusX * 2)
                Write(dc, label, bubble.Center.X - bubble.RadiusX, bubble.Center.Y - 6, bubble.RadiusX * 2,
                    background, TextAlignment.Center, 9);
            dc.Pop();
        }
        dc.Pop();
    }

    private void DrawHiddenTrace(DrawingContext dc, double lane, int rows)
    {
        if (tape.HiddenPrices.Count == 0) return;
        var trace = new StreamGeometry();
        using (var path = trace.Open())
        {
            long? newer = null;
            int gap = LastGapBefore(position);
            foreach (var trade in tape.HiddenPrices)
            {
                double age = (double)(position - trade.At) / PlayerState.TradeWindow;
                double x = PlayerTapeSeries.RightEdge(lane, age, Options.TapeMotion);
                double row = Math.Clamp(axis.DisplayRow(trade.Print.Price, rows), -rows, rows * 2);
                var point = new Point(x, Top + (row + .5) * RowHeight);
                if (newer is { } time)
                    while (gap >= 0 && tapeGaps[gap].From >= time) gap--;
                bool interrupted = newer != null && gap >= 0 && tapeGaps[gap].To > trade.At;
                if (newer == null || interrupted)
                {
                    path.BeginFigure(point, isFilled: false, isClosed: false);
                    dc.DrawEllipse(hiddenTrace.Brush, null, point, .6, .6);
                }
                else path.LineTo(point, isStroked: true, isSmoothJoin: true);
                newer = trade.At;
            }
        }
        dc.DrawGeometry(null, hiddenTrace, trace);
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
