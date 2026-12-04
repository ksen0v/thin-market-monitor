using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace ThinMarketMonitor;

internal sealed class PlayerLadder : DockPanel
{
    private readonly PlayerMarket market;
    private readonly PlayerLadderPlot plot;
    private readonly ScrollBar depth = new() { Orientation = Orientation.Vertical, SmallChange = 4, Width = 12 };
    private readonly TextBlock status;
    private readonly Button? orders;
    private PlayerBookView? view;

    public PlayerLadder(PlayerMarket source, Action pause)
    {
        market = source;
        Width = 249;
        Margin = new(0, 0, 1, 0);
        Background = Terminal.Brush("Plot");
        var symbol = new TextBlock { Text = source.Market.Ticker, FontWeight = FontWeights.SemiBold, FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis };
        var title = new DockPanel();
        title.Children.Add(new Border { Child = Terminal.VenueLogo(source.Market.Venue, 16), Margin = new(0, 0, 6, 0) });
        if (source.OrderSnapshots)
        {
            orders = new() { Content = "Заявки", Padding = new(5, 1, 5, 1), Margin = new(4, 0, 0, 0) };
            SetDock(orders, Dock.Right);
            orders.Click += (_, _) => { pause(); ShowOrders(); };
            title.Children.Add(orders);
        }
        title.Children.Add(symbol);
        var header = new StackPanel();
        header.Children.Add(title);
        header.Children.Add(new TextBlock { Text = source.Market.Source.Label, Foreground = Terminal.Brush("Muted"),
            Margin = new(0, 4, 0, 0), FontSize = 11 });
        status = new() { Foreground = Terminal.Brush("Muted"), FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new(0, 4, 0, 0), MinHeight = 14 };
        header.Children.Add(status);
        var cap = new Border { Child = header, Padding = new(8, 6, 8, 5), Background = Terminal.Brush("Surface"),
            BorderBrush = Terminal.Brush("Outline"), BorderThickness = new(0, 0, 1, 1), ToolTip = source.Detail + "\n" + source.Prints };
        SetDock(cap, Dock.Top);
        Children.Add(cap);
        var columns = new DockPanel { Margin = new(8, 4, 16, 4) };
        var quantity = new TextBlock { Text = $"Объём ({source.Quantity})", Foreground = Terminal.Brush("Muted"), FontSize = 10 };
        SetDock(quantity, Dock.Right);
        columns.Children.Add(quantity);
        columns.Children.Add(new TextBlock { Text = $"Цена ({source.Market.Quote})", Foreground = Terminal.Brush("Muted"), FontSize = 10 });
        SetDock(columns, Dock.Top);
        Children.Add(columns);
        AutomationProperties.SetName(depth, $"Глубина {source.Market.Label}");
        SetDock(depth, Dock.Right);
        Children.Add(depth);
        plot = new();
        AutomationProperties.SetName(plot, $"Стакан {source.Market.Label}");
        Children.Add(plot);
        plot.SizeChanged += (_, _) => UpdateDepth();
        plot.MouseWheel += (_, e) =>
        {
            if (!depth.IsEnabled) return;
            depth.Value -= Math.Sign(e.Delta) * 4;
            e.Handled = true;
        };
        plot.MouseDown += (_, e) => { if (e.ClickCount == 2) depth.Value = 0; };
        depth.ValueChanged += (_, _) => { plot.Offset = (int)depth.Value; plot.InvalidateVisual(); };
        plot.MouseMove += (_, e) =>
        {
            string? hint = plot.LevelAt(e.GetPosition(plot).Y) is { } row
                ? $"{row.Side}  {Number(row.Level.Price)} {market.Market.Quote}\n" +
                    $"Объём {Number(row.Level.Size)} {market.Quantity}" +
                    (row.Level.Orders is { } count ? $"\nЗаявок на уровне {count}" : "")
                : null;
            if (!Equals(hint, plot.ToolTip)) plot.ToolTip = hint;
        };
    }

    public void Show(PlayerBookView next)
    {
        if (ReferenceEquals(view, next)) return;
        view = next;
        int bidSize = next.Bids.Length, askSize = next.Asks.Length;
        string coverage = next.BookIssue ?? (next.TradeIssue != null ? "Лента прервана" : $"L2  {bidSize} bid / {askSize} ask");
        status.Text = coverage;
        status.Foreground = Terminal.Brush(next.BookIssue != null || next.TradeIssue != null ? "Falling" : "Muted");
        status.ToolTip = string.Join("\n", new[] { market.Detail, next.BookIssue, next.TradeIssue, next.OrderIssue }
            .Where(s => s != null));
        if (orders != null)
        {
            orders.IsEnabled = next.Orders != null;
            orders.ToolTip = next.OrderIssue ?? $"Снимок заявок в {PlayerPanel.ElapsedLabel(next.OrdersAt)}";
            ToolTipService.SetShowOnDisabled(orders, true);
        }
        UpdateDepth();
        plot.View = next;
        plot.InvalidateVisual();
    }

    private void UpdateDepth()
    {
        if (view == null) return;
        depth.Maximum = Math.Max(0, Math.Max(view.Bids.Length, view.Asks.Length) - plot.VisibleRows);
        depth.ViewportSize = plot.VisibleRows;
        depth.LargeChange = plot.VisibleRows;
        depth.IsEnabled = depth.Maximum > 0;
    }

    private void ShowOrders()
    {
        if (view?.Orders is not { } rows) return;
        var layout = new DockPanel { Margin = new(12) };
        var subtitle = new TextBlock { Foreground = Terminal.Brush("Muted"), Margin = new(0, 0, 0, 8),
            Text = $"Снимок в {PlayerPanel.ElapsedLabel(view.OrdersAt)} • до {PlayerStreams.LighterOrderLimit} заявок на сторону" };
        SetDock(subtitle, Dock.Top);
        var header = new TextBlock { Text = "Сторона            Цена              Объём    ID заявки", Margin = new(7, 0, 0, 5) };
        SetDock(header, Dock.Top);
        layout.Children.Add(subtitle);
        layout.Children.Add(header);
        var list = new ListBox { ItemsSource = rows.Select(row =>
            $"{(row.Side == BookSide.Bid ? "Bid" : "Ask"),-6}{Number(row.Price),15}{Number(row.Size),18}    {row.Id}").ToArray() };
        AutomationProperties.SetName(list, "Отдельные заявки");
        layout.Children.Add(list);
        var window = new Window
        {
            Owner = Window.GetWindow(this), WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = 560, Height = 470,
            MinWidth = 390, MinHeight = 230, Title = $"Заявки {market.Market.Label}", Content = layout
        };
        window.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) window.Close(); };
        window.ShowDialog();
    }

    public static string Number(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

    private sealed class PlayerLadderPlot : FrameworkElement
    {
        private const double RowHeight = 16;
        private const double SpreadHeight = 23;
        private readonly Brush text = Terminal.Brush("Text"), muted = Terminal.Brush("Muted");
        private readonly Brush bid = Terminal.Brush("Rising"), ask = Terminal.Brush("Falling");
        private readonly Brush bidFill = Terminal.Brush("RequiredSurface"), askFill = Terminal.Brush("ExcludedSurface");
        private readonly Brush plot = Terminal.Brush("Plot"), surface = Terminal.Brush("Surface");
        private readonly Pen outline = new(Terminal.Brush("Outline"), 1);
        private readonly Typeface face = new((FontFamily)Application.Current.FindResource("TerminalFont"), FontStyles.Normal,
            FontWeights.Normal, FontStretches.Normal);

        public PlayerBookView? View { get; set; }
        public int Offset { get; set; }
        public int VisibleRows => Math.Max(1, (int)((ActualHeight - SpreadHeight) / (2 * RowHeight)));
        private double Mid => Math.Floor((ActualHeight - SpreadHeight) / 2);

        public (BookSide Side, PlayerLevel Level)? LevelAt(double y)
        {
            if (View is not { BookIssue: null } book) return null;
            if (y < Mid)
            {
                int row = (int)Math.Ceiling((Mid - y) / RowHeight) - 1;
                if (row < VisibleRows && row + Offset < book.Asks.Length) return (BookSide.Ask, book.Asks[row + Offset]);
            }
            else if (y >= Mid + SpreadHeight)
            {
                int row = (int)((y - Mid - SpreadHeight) / RowHeight);
                if (row < VisibleRows && row + Offset < book.Bids.Length) return (BookSide.Bid, book.Bids[row + Offset]);
            }
            return null;
        }

        protected override void OnRender(DrawingContext dc)
        {
            double width = ActualWidth, height = ActualHeight, mid = Mid;
            if (width <= 0 || mid < 0) return;
            dc.DrawRectangle(plot, null, new(0, 0, width, height));
            if (View is not { } book) return;
            if (book.BookIssue is { } problem)
            {
                Write(dc, problem, 8, mid, width - 16, ask, TextAlignment.Center);
                return;
            }
            int count = VisibleRows;
            decimal maximum = 0;
            for (int i = Offset; i < Offset + count; i++)
            {
                if (i < book.Asks.Length) maximum = Math.Max(maximum, book.Asks[i].Size);
                if (i < book.Bids.Length) maximum = Math.Max(maximum, book.Bids[i].Size);
            }
            for (int i = 0; i < count; i++)
            {
                int index = i + Offset;
                if (index < book.Asks.Length) DrawLevel(book.Asks[index], mid - (i + 1) * RowHeight, ask, askFill);
                if (index < book.Bids.Length) DrawLevel(book.Bids[index], mid + SpreadHeight + i * RowHeight, bid, bidFill);
            }
            dc.DrawRectangle(surface, null, new(0, mid, width, SpreadHeight));
            dc.DrawLine(outline, new(0, mid + .5), new(width, mid + .5));
            dc.DrawLine(outline, new(0, mid + SpreadHeight - .5), new(width, mid + SpreadHeight - .5));
            string spread = book.Asks.Length != 0 && book.Bids.Length != 0
                ? $"Спред {Number(book.Asks[0].Price - book.Bids[0].Price)}" : "Одна сторона пуста";
            if (Offset > 0) spread += $"  /  +{Offset} ур.";
            Write(dc, spread, 8, mid + 4, width - 16, muted, TextAlignment.Center);

            void DrawLevel(PlayerLevel level, double y, Brush color, Brush fill)
            {
                double volumeWidth = maximum == 0 ? 0 : (double)(level.Size / maximum) * width * .54;
                if (volumeWidth > 0) dc.DrawRectangle(fill, null, new(width - volumeWidth, y, volumeWidth, RowHeight - 1));
                double priceWidth = width * .49;
                Write(dc, Number(level.Price), 8, y + 1, priceWidth - 8, color);
                Write(dc, Number(level.Size), priceWidth, y + 1, width - priceWidth - 6, text, TextAlignment.Right);
            }
        }

        private void Write(DrawingContext dc, string label, double x, double y, double width, Brush color,
            TextAlignment alignment = TextAlignment.Left)
        {
            if (width <= 0) return;
            var value = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, 11,
                color, VisualTreeHelper.GetDpi(this).PixelsPerDip)
            { MaxTextWidth = width, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis, TextAlignment = alignment };
            dc.DrawText(value, new(x, y));
        }
    }
}

public sealed class PlayerGapStrip : FrameworkElement
{
    private long duration;
    private PlayerGap[] gaps = [];

    internal void Show(PlayerIndex index, bool trailingLoss)
    {
        (duration, gaps) = (index.Duration, index.Gaps);
        TrailingLoss = trailingLoss;
        InvalidateVisual();
    }

    private bool TrailingLoss { get; set; }

    protected override void OnRender(DrawingContext dc)
    {
        if (duration <= 0 || ActualWidth <= 0) return;
        Brush brush = Terminal.Brush("Falling");
        foreach (var gap in gaps)
        {
            double left = Math.Clamp((double)gap.From / duration * ActualWidth, 0, Math.Max(0, ActualWidth - 1));
            double right = Math.Clamp((double)gap.To / duration * ActualWidth, left, ActualWidth);
            dc.DrawRectangle(brush, null, new(left, 0, Math.Max(1, right - left), ActualHeight));
        }
        if (TrailingLoss) dc.DrawRectangle(brush, null, new(Math.Max(0, ActualWidth - 4), 0, 4, ActualHeight));
    }
}
