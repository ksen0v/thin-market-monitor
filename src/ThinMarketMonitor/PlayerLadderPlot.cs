using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace ThinMarketMonitor;

internal sealed class PlayerLadderPlot : FrameworkElement
{
    internal const double RowHeight = 16;
    private readonly Brush muted = Terminal.Brush("Muted");
    private readonly Pen outline = new(Terminal.Brush("Outline"), 1);
    private readonly Pen rule = new(Terminal.Brush("GridLine"), 1);
    private readonly Pen tradeTrace = new(Solid(159, 159, 149), 1);
    private readonly Pen bubbleEdge = new(Brushes.Black, 1);
    private IReadOnlyDictionary<PlayerSetting, Brush> colors;
    private readonly Dictionary<Brush, Brush> inks = [];
    private readonly Dictionary<(string Label, Brush Ink, double Width), FormattedText> labels = [];
    private Point? pointer;
    private double? previewTapePercent;
    private static readonly PlayerSetting[] Tiers = [PlayerSetting.TierOneColor, PlayerSetting.TierTwoColor,
        PlayerSetting.TierThreeColor, PlayerSetting.TierFourColor];
    private Typeface face, bold;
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
        BookFont = PlayerAppearance.BookFont(options.BookFontFamily);
        face = new(BookFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        bold = new(BookFont, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        colors = Palette(options);
        ClipToBounds = true;
        Focusable = true;
        SizeChanged += (_, _) => RefreshGrid();
    }

    internal PlayerBookView? View { get; private set; }
    internal PlayerLadderSettings Options { get; private set; }
    internal FontFamily BookFont { get; private set; }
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
    internal double TapeWidth => Math.Floor(ActualWidth * (previewTapePercent ?? Options.TapePercent) / 100);
    internal bool OverDivider(Point point) => ActualWidth >= 48 && Math.Abs(point.X - TapeWidth) <= 3;

    internal void PreviewTapeWidth(double? percent)
    {
        previewTapePercent = percent;
        InvalidateVisual();
    }

    internal void Hover(Point? point)
    {
        if (pointer == point) return;
        pointer = point;
        InvalidateVisual();
    }

    private static IReadOnlyDictionary<PlayerSetting, Brush> Palette(PlayerLadderSettings options) =>
        PlayerAppearance.Colors.Keys.ToDictionary(field => field, field => PlayerAppearance.Brush(options, field));

    private Brush Ink(Brush fill)
    {
        if (!inks.TryGetValue(fill, out var ink)) inks[fill] = ink = PlayerAppearance.Ink(fill);
        return ink;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        labels.Clear();
        base.OnDpiChanged(oldDpi, newDpi);
    }
    private double VolumeWidth => Math.Floor((ActualWidth - TapeWidth) * (ActualWidth < 65 ? .24 : .49));
    internal bool OverTape(Point point) => point.X < TapeWidth;

    public void ShowBook(PlayerBookView? book, PlayerLadderSettings settings)
    {
        if (ReferenceEquals(View, book) && Options == settings) return;
        if (Options.BookFontFamily != settings.BookFontFamily)
        {
            BookFont = PlayerAppearance.BookFont(settings.BookFontFamily);
            face = new(BookFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            bold = new(BookFont, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            labels.Clear();
        }
        if (Options != settings && PlayerAppearance.Colors.Keys.Any(field => Options.Color(field) != settings.Color(field)))
        {
            colors = Palette(settings);
            inks.Clear();
            labels.Clear();
        }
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
        if (OverTape(point) || point.X >= ActualWidth || View is not { BookIssue: null } || axis.Reference == null) return null;
        int row = (int)Math.Floor((point.Y - Top) / RowHeight);
        if (row < 0 || row >= VisibleRows || axis.RowPrice(row, VisibleRows) is not { } price) return null;
        ReadRows();
        var values = rows[row];
        BookSide side;
        if (values.Ask.Levels != 0 && values.Bid.Levels != 0)
            side = point.Y - Top - row * RowHeight < RowHeight / 2 ? BookSide.Ask : BookSide.Bid;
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
        dc.DrawRectangle(colors[PlayerSetting.TapeColor], null, new(0, 0, width, height));
        dc.DrawRectangle(colors[PlayerSetting.BookColor], null, new(tape, 0, width - tape, height));
        dc.DrawLine(outline, new(tape + .5, 0), new(tape + .5, height));
        if (axis.Center == null) return;
        ReadRows();
        DrawBook(dc);
        if (Mark?.Position is { } open) DrawPosition(dc, open);
        DrawTrades(dc);
        DrawHover(dc);
        foreach (var (limit, row, button) in LimitButtons())
        {
            Brush color = colors[limit.Side == PlayerSide.Buy ? PlayerSetting.BestBidColor : PlayerSetting.BestAskColor];
            dc.DrawRectangle(null, new Pen(color, 1), new Rect(tape + .5, row.Top + .5, Math.Max(0, width - tape - 1), RowHeight - 1));
            dc.DrawRoundedRectangle(color, null, button, 2, 2);
            Write(dc, "×", button.Left, button.Top, button.Width, Ink(color), TextAlignment.Center);
        }
    }

    private void DrawPosition(DrawingContext dc, PlayerSimPosition open)
    {
        double x = TapeWidth + 1, width = Math.Max(0, ActualWidth - x);
        double y = DisplayY(open.Entry);
        var bid = colors[PlayerSetting.BestBidColor];
        var ask = colors[PlayerSetting.BestAskColor];
        if (open.Exit is { } exit && open.BreakEven is { } zero && open.Profit is { } pnl && pnl != 0)
        {
            double from = DisplayY(zero);
            double end = DisplayY(exit);
            if (end == from) end += exit > zero ? -3 : 3;
            double top = Math.Clamp(Math.Min(from, end), 0, ActualHeight);
            double bottom = Math.Clamp(Math.Max(from, end), 0, ActualHeight);
            dc.PushOpacity(.23);
            dc.DrawRectangle(pnl > 0 ? bid : ask, null, new(x, top, width, bottom - top));
            dc.Pop();
        }
        if (y >= 0 && y <= ActualHeight)
            dc.DrawLine(new Pen(open.Side == PlayerSide.Buy ? bid : ask, 1), new(x, y), new(ActualWidth, y));
    }

    private IEnumerable<(PlayerSimLimit Limit, Rect Row, Rect Button)> LimitButtons()
    {
        if (Mark?.Limits is not { Count: > 0 } limits || axis.Center == null || View?.BookIssue != null) yield break;
        var perRow = new Dictionary<int, int>();
        foreach (var limit in limits)
        {
            if (axis.RowOf(limit.Price, VisibleRows) is not { } row) continue;
            int index = perRow.GetValueOrDefault(row);
            perRow[row] = index + 1;
            double size = Math.Min(18, TapeWidth);
            double x = TapeWidth - size * (index + 1);
            if (size < 6 || x < 0) continue;
            double y = Top + row * RowHeight;
            yield return (limit, new Rect(TapeWidth, y, ActualWidth - TapeWidth, RowHeight), new Rect(x, y + 1, size, RowHeight - 2));
        }
    }

    internal int? LimitAt(Point point)
    {
        foreach (var (limit, _, button) in LimitButtons())
            if (button.Contains(point)) return limit.Id;
        return null;
    }

    internal (decimal Distance, double Amount, bool Dollars)? HoverMeasure(Point point)
    {
        if (LevelAt(point) is not { } hit || View is not { } book) return null;
        var levels = hit.Side == BookSide.Ask ? book.Asks : book.Bids;
        if (levels.Length == 0) return null;
        int target = (int)Math.Floor((point.Y - Top) / RowHeight);
        decimal best = levels[0].Price;
        double bestRow = axis.DisplayRow(best, VisibleRows);
        if (hit.Side == BookSide.Ask ? target > bestRow : target < bestRow) return null;
        bool dollars = Options.Dollars && volume.CanShowDollars;
        double total = 0;
        foreach (var level in levels)
        {
            double row = axis.DisplayRow(level.Price, VisibleRows);
            if (hit.Side == BookSide.Ask ? row < target : row > target) break;
            if (row == target && axis.RowOf(level.Price, VisibleRows) != target) continue;
            total += dollars ? volume.Dollars(level.Price, level.Size) : volume.Coins(level.Price, level.Size);
        }
        decimal distance = target == bestRow ? 0 : Math.Abs((hit.Lower - best) / best) * 100;
        return (distance, total, dollars);
    }

    private void DrawHover(DrawingContext dc)
    {
        if (pointer is not { } point || HoverMeasure(point) is not { } measure) return;
        Brush color = colors[PlayerSetting.HoverColor];
        double y = Top + Math.Floor((point.Y - Top) / RowHeight) * RowHeight;
        dc.PushOpacity(.45);
        dc.DrawRectangle(color, null, new Rect(TapeWidth, y, ActualWidth - TapeWidth, RowHeight));
        dc.Pop();
        double right = TapeWidth;
        foreach (var (_, row, button) in LimitButtons())
            if (row.Top == y) right = Math.Min(right, button.Left);
        double width = Math.Min(right, 60), x = right - width;
        if (width < 2) return;
        double top = Math.Clamp(y, 0, Math.Max(0, ActualHeight - 28));
        dc.DrawRoundedRectangle(color, null, new Rect(x, top, width, 28), 2, 2);
        Write(dc, measure.Distance.ToString("0.##", CultureInfo.InvariantCulture) + "%", x, top + 1,
            width - 3, Ink(color), TextAlignment.Right, 10);
        Write(dc, PlayerAppearance.Amount(measure.Amount), x, top + 14,
            width - 3, Ink(color), TextAlignment.Right, 10);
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
        Brush bookInk = Ink(colors[PlayerSetting.BookColor]);
        double scale = volume.CanShowDollars && !Options.AutoVolume ? (double)Options.FullCell :
            rows.Select(row => Math.Max(ScaleValue(row.Ask), ScaleValue(row.Bid))).DefaultIfEmpty().Max();
        int? bestAsk = axis.BestAsk is { } a ? axis.RowOf(a, rows.Length) : null;
        int? bestBid = axis.BestBid is { } b ? axis.RowOf(b, rows.Length) : null;
        for (int i = 0; i < rows.Length; i++)
        {
            if (axis.RowPrice(i, rows.Length) is not { } price) continue;
            double y = Top + RowHeight * i;
            var row = rows[i];
            bool asks = row.Ask.Levels != 0, bids = row.Bid.Levels != 0;
            if (asks && bids)
            {
                DrawSide(row.Ask, price, y, RowHeight / 2, i == bestAsk ? PlayerSetting.BestAskColor : null);
                DrawSide(row.Bid, price, y + RowHeight / 2, RowHeight / 2, i == bestBid ? PlayerSetting.BestBidColor : null);
            }
            else
                DrawSide(asks ? row.Ask : row.Bid, price, y, RowHeight,
                    i == bestAsk ? PlayerSetting.BestAskColor : i == bestBid ? PlayerSetting.BestBidColor : null);
            dc.DrawLine(rule, new(tape + 1, y + RowHeight - .5), new(width, y + RowHeight - .5));
        }

        double ScaleValue(Totals total) => volume.CanShowDollars ? total.Dollars : total.Coins;

        void DrawSide(Totals total, decimal price, double y, double height, PlayerSetting? quote)
        {
            Brush foreground = bookInk;
            double font = height == RowHeight ? 11 : 7;
            if (quote is { } field)
            {
                var fill = colors[field];
                dc.DrawRectangle(fill, null, new Rect(tape, y, width - tape, height));
                foreground = Ink(fill);
            }
            double amount = dollars ? total.Dollars : total.Coins;
            if (cell > 3 && amount > 0 && total.Coins >= (double)Options.LevelCoinMinimum &&
                (!volume.CanShowDollars || total.Dollars >= (double)Options.LevelMinimum))
            {
                int tier = VolumeTier(total.Dollars);
                string label = PlayerAppearance.Amount(amount);
                Write(dc, label, tape + 2, y, cell - 3, foreground, TextAlignment.Left, font);
                if (quote == null)
                {
                    var fill = colors[tier < 0 ? PlayerSetting.FillColor : Tiers[tier]];
                    double bar = scale > 0 ? Math.Clamp(ScaleValue(total) / scale, 0, 1) * (cell - 1) : 0;
                    if (bar > 0)
                    {
                        var bounds = new Rect(tape + 1, y + 1, bar, height - 2);
                        dc.DrawRectangle(fill, null, bounds);
                        dc.PushClip(new RectangleGeometry(bounds));
                        Write(dc, label, tape + 2, y, cell - 3, Ink(fill), TextAlignment.Left, font);
                        dc.Pop();
                    }
                }
            }
            Write(dc, PlayerAppearance.Price(price, Options), tape + cell + 2, y, width - tape - cell - 4,
                foreground, TextAlignment.Right, font);
        }
    }

    private int VolumeTier(double amount)
    {
        if (Options.VolumeFour > 0 && amount >= (double)Options.VolumeFour) return 3;
        if (Options.VolumeThree > 0 && amount >= (double)Options.VolumeThree) return 2;
        if (Options.VolumeTwo > 0 && amount >= (double)Options.VolumeTwo) return 1;
        return Options.VolumeOne > 0 && amount >= (double)Options.VolumeOne ? 0 : -1;
    }

    private double DisplayY(decimal price) => Top + (axis.DisplayRow(price, VisibleRows) + .5) * RowHeight;

    private void DrawTrades(DrawingContext dc)
    {
        double lane = TapeWidth, height = ActualHeight;
        ReadTape();
        if (tape.Ticks.Count == 0 || lane < 5 || height < 12) return;
        painted.Clear();
        double usdScale = Options.FullPrint > 0 ? (double)Options.FullPrint : 1_000;
        bool dollars = Options.Dollars && volume.CanShowDollars;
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
            double rx = PrintRadius(tick, dollars, lane);
            double from = Math.Max(-rows, topRow), to = Math.Min(2 * rows, bottomRow);
            double ry = tick.Levels == 1 ? rx : Math.Max(11, (to - from + 1) * RowHeight / 2);
            double centerY = Top + (from + to + 1) * RowHeight / 2;
            double ratio = Math.Clamp(volume.CanShowDollars ? tick.Dollars / usdScale : tick.Amount, 0, 1);
            double opacity = (.66 + .34 * Math.Sqrt(ratio)) * (1 - Math.Clamp(age, 0, 1) * .32);
            bubbles.Add(new(tick, new(right - rx, centerY), rx, ry, opacity));
        }
        for (int i = bubbles.Count - 1; i >= 0; i--)
        {
            var bubble = bubbles[i];
            var tick = bubble.Tick;
            Brush hue = PrintHue(tick);
            bool large = (Options.LargeTradeFrom > 0 || Options.LargeTradeTo > 0) &&
                tick.Amount >= (double)Options.LargeTradeFrom && (Options.LargeTradeTo == 0 || tick.Amount <= (double)Options.LargeTradeTo);
            dc.PushOpacity(bubble.Opacity);
            dc.DrawEllipse(hue, large ? new Pen(colors[PlayerSetting.TierOneColor], 2) : bubbleEdge,
                bubble.Center, bubble.RadiusX, bubble.RadiusY);
            var label = PrintText(tick, dollars, lane);
            dc.DrawText(label, new Point(bubble.Center.X - label.Width / 2, bubble.Center.Y - label.Height / 2));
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
                    x -= PrintRadius(tick, Options.Dollars && volume.CanShowDollars, lane);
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

    private Brush PrintHue(PlayerTapeSeries.Tick tick) => tick.Row.Print.Side switch
    {
        PlayerSide.Buy => colors[PlayerSetting.BuyPrintColor],
        PlayerSide.Sell => colors[PlayerSetting.SellPrintColor],
        _ => muted
    };

    private double PrintRadius(PlayerTapeSeries.Tick tick, bool dollars, double lane) =>
        Math.Min(Math.Max(2, (lane - 2) / 2), Math.Max(12, PrintText(tick, dollars, lane).Width / 2 + 5)
            + (tick.Levels - 1) * RowHeight / 2);

    private FormattedText PrintText(PlayerTapeSeries.Tick tick, bool dollars, double lane)
    {
        string label = PlayerAppearance.Amount(dollars ? tick.Dollars : tick.Coins);
        Brush ink = Ink(PrintHue(tick));
        var key = (label, ink, lane);
        if (labels.TryGetValue(key, out var cached)) return cached;
        if (labels.Count >= 512) labels.Clear();
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var text = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, bold, 11, ink, dpi);
        double max = Math.Max(1, lane - 8);
        if (text.Width > max) text.SetFontSize(Math.Max(1, 11 * max / text.Width));
        return labels[key] = text;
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
