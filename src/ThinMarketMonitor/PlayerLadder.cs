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
    private const string DragFormat = "ThinMarketMonitor.PlayerLadder";
    private readonly PlayerMarket market;
    private readonly DateTimeOffset started;
    private readonly PlayerVolume volume;
    private readonly PlayerLadderPlot plot;
    private readonly Border header, simulationOverlay;
    private readonly TextBlock simulationStatus;
    private readonly Button scale, cancel;
    private readonly Button? orders;
    private readonly Action<PlayerSetting, PlayerLadderSettings, PlayerSettingScope> save;
    private readonly Action<PlayerSimAction, decimal, decimal> enter;
    private PlayerBookView? view;
    private IEnumerable<PlayerTapeRow> tape = [];
    private long position;
    private PlayerLadderSettings options;
    private Point? dragOrigin;
    private Point? panOrigin;

    public PlayerLadder(PlayerMarket source, DateTimeOffset started, decimal? tick, PlayerLadderSettings settings, PlayerGap[] tapeGaps,
        Action<PlayerSetting, PlayerLadderSettings, PlayerSettingScope> save, Action pause, Action close,
        Action<PlayerSimAction, decimal, decimal> enter, Action cancelOrder, Action<PlayerLadder, PlayerLadder, bool> reorder)
    {
        market = source;
        this.started = started;
        this.save = save;
        this.enter = enter;
        volume = new(source);
        options = settings.Normalize();
        Background = Terminal.Brush("Plot");
        ClipToBounds = true;
        plot = new(source, tick, options, tapeGaps);
        var title = new DockPanel();
        var dismiss = ToolButton("×", $"Закрыть стакан {source.Market.Label}");
        SetDock(dismiss, Dock.Right);
        dismiss.Click += (_, _) => close();
        title.Children.Add(dismiss);
        var gear = ToolButton("⚙", $"Настройки стакана {source.Market.Label}");
        SetDock(gear, Dock.Right);
        gear.Click += (_, _) => EditSettings();
        title.Children.Add(gear);
        scale = ToolButton("", "Сжатие стакана", 34);
        SetDock(scale, Dock.Right);
        title.Children.Add(scale);
        UpdateScaleChoices();
        scale.Click += (_, _) => { if (scale.ContextMenu is { } menu) menu.IsOpen = true; };
        if (source.OrderSnapshots)
        {
            orders = ToolButton("≡", "Отдельные заявки");
            SetDock(orders, Dock.Right);
            orders.Click += (_, _) => { pause(); ShowOrders(); };
            title.Children.Add(orders);
        }
        var identity = new DockPanel { Background = Brushes.Transparent, Cursor = Cursors.SizeAll };
        identity.Children.Add(new Border { Child = Terminal.VenueLogo(source.Market.Venue, 13), Margin = new(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center });
        var product = new TextBlock { Text = source.Market.Contract == null ? "S" : "F", Foreground = Terminal.Brush("Muted"),
            FontSize = 9, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 4, 0) };
        identity.Children.Add(product);
        identity.Children.Add(new TextBlock { Text = source.Market.Ticker, FontWeight = FontWeights.SemiBold, FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        identity.MouseLeftButtonDown += (_, e) => { dragOrigin = e.GetPosition(identity); identity.CaptureMouse(); };
        identity.MouseLeftButtonUp += (_, _) => { dragOrigin = null; identity.ReleaseMouseCapture(); };
        identity.LostMouseCapture += (_, _) => dragOrigin = null;
        identity.MouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || dragOrigin is not { } from) return;
            Vector moved = e.GetPosition(identity) - from;
            if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            dragOrigin = null;
            identity.ReleaseMouseCapture();
            DragDrop.DoDragDrop(identity, new DataObject(DragFormat, this), DragDropEffects.Move);
        };
        title.Children.Add(identity);
        header = new() { Child = title, Padding = new(4, 2, 2, 2), Background = Terminal.Brush("Surface"),
            BorderBrush = Terminal.Brush("Outline"), BorderThickness = new(0, 0, 0, 1),
            ToolTip = HeaderHint() };
        SetDock(header, Dock.Top);
        Children.Add(header);
        SizeChanged += (_, _) =>
        {
            double buttonWidth = Math.Clamp(ActualWidth * .30, 7, 17);
            dismiss.Width = gear.Width = buttonWidth;
            scale.Visibility = ActualWidth >= 120 ? Visibility.Visible : Visibility.Collapsed;
            product.Visibility = ActualWidth >= 80 ? Visibility.Visible : Visibility.Collapsed;
            if (orders != null) orders.Visibility = ActualWidth >= 95 ? Visibility.Visible : Visibility.Collapsed;
        };
        AllowDrop = true;
        DragOver += (_, e) =>
        {
            if (e.Data.GetData(DragFormat) is not PlayerLadder from || ReferenceEquals(from, this)) return;
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
            header.Background = Terminal.Brush("AccentSurface");
        };
        DragLeave += (_, _) => header.Background = Terminal.Brush("Surface");
        Drop += (_, e) =>
        {
            header.Background = Terminal.Brush("Surface");
            if (e.Data.GetData(DragFormat) is not PlayerLadder from || ReferenceEquals(from, this)) return;
            e.Handled = true;
            reorder(from, this, e.GetPosition(this).X >= ActualWidth / 2);
        };

        var body = new Grid();
        AutomationProperties.SetName(plot, $"Стакан {source.Market.Label}");
        body.Children.Add(plot);
        var simulation = new DockPanel { Background = Terminal.Brush("Surface") };
        simulationStatus = new() { FontSize = 10, Margin = new(5, 3, 5, 3), TextTrimming = TextTrimming.CharacterEllipsis };
        cancel = ToolButton("×", "Снять учебную лимитную заявку");
        SetDock(cancel, Dock.Right);
        cancel.Click += (_, _) => cancelOrder();
        simulation.Children.Add(cancel);
        simulation.Children.Add(simulationStatus);
        simulationOverlay = new() { Child = simulation, Background = Terminal.Brush("Surface"), BorderBrush = Terminal.Brush("Outline"),
            BorderThickness = new(0, 1, 1, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed };
        body.Children.Add(simulationOverlay);
        Children.Add(body);

        plot.MouseWheel += (_, e) =>
        {
            plot.Pan(Math.Sign(e.Delta) * options.ScrollRows);
            e.Handled = true;
        };
        plot.MouseDown += (_, e) =>
        {
            var point = e.GetPosition(plot);
            plot.Focus();
            if (e.ChangedButton == MouseButton.Middle || e.ChangedButton == MouseButton.Left && plot.OverTape(point))
            {
                if (e.ClickCount == 2) plot.CenterBook();
                else { panOrigin = point; plot.CaptureMouse(); }
                e.Handled = true;
            }
            else if (e.ClickCount == 1) e.Handled = TrySimulateAt(point, e.ChangedButton);
        };
        plot.MouseUp += (_, _) =>
        {
            if (panOrigin == null) return;
            panOrigin = null;
            plot.ReleaseMouseCapture();
        };
        plot.LostMouseCapture += (_, _) => panOrigin = null;
        plot.MouseMove += (_, e) =>
        {
            var point = e.GetPosition(plot);
            if (panOrigin is { } origin)
            {
                int rows = (int)((point.Y - origin.Y) / PlayerLadderPlot.RowHeight);
                if (rows != 0)
                {
                    plot.Pan(rows);
                    panOrigin = new(origin.X, origin.Y + rows * PlayerLadderPlot.RowHeight);
                }
                return;
            }
            plot.Cursor = plot.OverTape(point) ? Cursors.ScrollNS : Cursors.Arrow;
            string? hint = plot.TradeAt(point) is { } print ? TradeDetail(print) :
                plot.LevelAt(point) is { } row ? LevelDetail(row) : view?.BookIssue;
            if (!Equals(hint, plot.ToolTip)) plot.ToolTip = hint;
        };
        plot.KeyDown += (_, e) =>
        {
            switch (e.Key)
            {
                case Key.Home: plot.CenterBook(); break;
                case Key.Up: plot.Pan(options.ScrollRows); break;
                case Key.Down: plot.Pan(-options.ScrollRows); break;
                case Key.PageUp: plot.Pan(plot.VisibleRows - 1); break;
                case Key.PageDown: plot.Pan(1 - plot.VisibleRows); break;
                default: return;
            }
            e.Handled = true;
        };
        UpdateScale();
    }

    private static Button ToolButton(string text, string label, double width = 17)
    {
        var button = new Button { Content = text, Padding = new(0), Width = width, MinHeight = 19,
            Margin = new(2, 0, 0, 0), ToolTip = label, FontSize = 10,
            BorderThickness = new(0), Background = Brushes.Transparent };
        AutomationProperties.SetName(button, label);
        return button;
    }

    internal int VisiblePrintCount => plot.VisiblePrintCount;

    internal bool TrySimulateAt(Point point, MouseButton button)
    {
        if (button is not (MouseButton.Left or MouseButton.Right) || plot.LevelAt(point) is not { } row) return false;
        PlayerAmountUnit unit = volume.Unit(options.OrderUnit);
        if (unit == PlayerAmountUnit.Dollars && !volume.CanShowDollars)
        {
            ShowSimulationMessage("Для рынка доступен рабочий объём в монетах или контрактах.");
            return true;
        }
        decimal amount = unit == PlayerAmountUnit.Dollars ? options.OrderDollars : options.OrderCoins;
        enter(PlayerSimAction.FromClick(row.Side, button == MouseButton.Right) with { Unit = unit }, row.Limit, amount);
        return true;
    }

    public void Show(PlayerBookView next, IEnumerable<PlayerTapeRow> prints, long at, PlayerSimMark? mark)
    {
        (tape, position) = (prints, at);
        if (!ReferenceEquals(view, next))
        {
            view = next;
            header.ToolTip = HeaderHint();
            header.BorderBrush = Terminal.Brush(next.BookIssue != null || next.TradeIssue != null ? "Falling" : "Outline");
            if (orders != null)
            {
                orders.IsEnabled = next.Orders != null;
                orders.ToolTip = next.OrderIssue ?? $"Снимок заявок в {PlayerPanel.ElapsedLabel(next.OrdersAt)}";
                ToolTipService.SetShowOnDisabled(orders, true);
            }
        }
        plot.ShowBook(next, options);
        UpdateScale();
        UpdateTape();
        ShowSimulation(mark);
    }

    public void RefreshPreferences(PlayerLadderSettings next)
    {
        if (next == options) return;
        options = next;
        plot.ShowBook(view, options);
        UpdateScaleChoices();
        UpdateScale();
        UpdateTape();
    }

    private void UpdateScale()
    {
        scale.Content = options.Aggregation == PlayerAggregation.Ticks ? $"{options.Group}×" : $"{Number(options.Percent)}%";
        scale.ToolTip = plot.Step > 0 ? $"Шаг цены {Number(plot.Step)} {market.Market.Quote}" : "Сжатие стакана";
    }

    private void UpdateScaleChoices()
    {
        var menu = new ContextMenu { Placement = PlacementMode.Bottom, PlacementTarget = scale, MaxHeight = 420 };
        bool percent = options.Aggregation == PlayerAggregation.Percent;
        AddChoices(menu.Items, percent);
        var alternate = new MenuItem { Header = percent ? "Кратность ×" : "Шаг в процентах" };
        AddChoices(alternate.Items, !percent);
        menu.Items.Add(new Separator());
        menu.Items.Add(alternate);
        scale.ContextMenu = menu;

        void AddChoices(ItemCollection items, bool asPercent)
        {
            var mode = asPercent ? PlayerAggregation.Percent : PlayerAggregation.Ticks;
            var presets = asPercent ? options.PercentPresets : options.TickPresets;
            if (!PlayerLadderSettings.TryPresets(presets, asPercent ? PlayerLadderSettings.IsPercentPreset :
                PlayerLadderSettings.IsTickPreset, out var values)) return;
            foreach (decimal value in values)
            {
                var item = new MenuItem { Header = $"{Number(value)}{(asPercent ? "%" : "×")}" };
                item.Click += (_, _) =>
                {
                    if (options.Aggregation != mode)
                        save(PlayerSetting.Aggregation, options with { Aggregation = mode }, PlayerSettingScope.Instrument);
                    if (asPercent) save(PlayerSetting.Percent, options with { Percent = value }, PlayerSettingScope.Instrument);
                    else save(PlayerSetting.Group, options with { Group = (int)value }, PlayerSettingScope.Instrument);
                };
                items.Add(item);
            }
        }
    }

    private string HeaderHint() => string.Join("\n", new[] { market.Market.Label, market.Detail, market.Prints,
        view?.BookIssue, view?.TradeIssue, view?.OrderIssue }.Where(value => value != null));

    private void UpdateTape()
    {
        plot.ShowTrades(tape, position);
    }

    internal void ShowSimulation(PlayerSimMark? mark)
    {
        if (Equals(plot.Mark, mark)) return;
        plot.Mark = mark;
        simulationStatus.Text = mark?.Text ?? "";
        simulationStatus.ToolTip = mark?.Detail;
        simulationStatus.Foreground = Terminal.Brush(mark?.Side == PlayerSide.Buy ? "Rising" : "Falling");
        cancel.Visibility = mark?.Pending == true ? Visibility.Visible : Visibility.Collapsed;
        simulationOverlay.Visibility = mark == null ? Visibility.Collapsed : Visibility.Visible;
        plot.InvalidateVisual();
    }

    internal void ShowSimulationMessage(string message)
    {
        simulationStatus.Text = message;
        simulationStatus.ToolTip = message;
        simulationStatus.Foreground = Terminal.Brush("Falling");
        cancel.Visibility = plot.Mark?.Pending == true ? Visibility.Visible : Visibility.Collapsed;
        simulationOverlay.Visibility = Visibility.Visible;
    }

    private string LevelDetail(PlayerLadderPlot.PriceHit row)
    {
        string range = Number(row.Lower);
        if (plot.Step <= decimal.MaxValue - row.Lower) range += $"–{Number(row.Lower + plot.Step)}";
        string detail = $"{row.Side}  {range} {market.Market.Quote}";
        if (row.Volume.Levels > 0)
        {
            detail += $"\n{Precise(row.Volume.Coins)} {volume.CoinUnit}";
            if (volume.CanShowDollars) detail += $" · {Precise(row.Volume.Dollars)} $";
            if (row.Volume.Orders is { } count) detail += $"\nЗаявок {count}";
        }
        return detail + (row.Side == BookSide.Ask ? "\nЛКМ · лонг по рынку   ПКМ · лимитная продажа" :
            "\nЛКМ · лимитная покупка   ПКМ · шорт по рынку");
    }

    private string TradeDetail(PlayerTapeSeries.Tick tick)
    {
        var row = tick.Row;
        var trade = row.Print;
        string side = trade.Side == PlayerSide.Buy ? "Покупка" : trade.Side == PlayerSide.Sell ? "Продажа" : "Сторона неизвестна";
        string detail = $"{side} {Precise(volume.Coins(trade.Price, trade.Size))} {volume.CoinUnit} по {Number(trade.Price)} {market.Market.Quote}";
        if (volume.CanShowDollars) detail += $"\n{Precise(volume.Dollars(trade.Price, trade.Size))} $";
        if (tick.Count > 1)
            detail += $"\nСделок {tick.Count} · ступеней исполнения {tick.Levels} · {Number(tick.Low)}–{Number(tick.High)}";
        detail += $"\nВ записи {PlayerPanel.ElapsedLabel(row.At)} · получено {started.AddTicks(row.At * 10).ToLocalTime():HH:mm:ss.fff}";
        if (trade.ExchangeTime is > 0 and <= 253402300799999999)
            detail += $"\nВремя биржи {DateTimeOffset.UnixEpoch.AddTicks(trade.ExchangeTime * 10).ToLocalTime():HH:mm:ss.ffffff}";
        if (trade.Id != null) detail += $"\nID сделки {trade.Id}";
        if (trade.BidOrder != null) detail += $"\nID bid {trade.BidOrder}";
        if (trade.AskOrder != null) detail += $"\nID ask {trade.AskOrder}";
        if (trade.Liquidation) detail += "\nЛиквидация";
        if (trade.Rpi) detail += "\nRPI";
        return detail;
    }

    private void EditSettings()
    {
        var content = new DockPanel { Margin = new(12) };
        var done = new Button { Content = "Готово", HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 8, 0, 0),
            Style = Terminal.Style("PrimaryButton"), IsCancel = true };
        SetDock(done, Dock.Bottom);
        content.Children.Add(done);
        content.Children.Add(new ScrollViewer { Content = new PlayerOptionsEditor(options, market.Market.Source, save),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var window = new Window { Owner = Window.GetWindow(this), WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 480, Height = 605, MinWidth = 350, MinHeight = 300, Title = market.Market.Label, Content = content };
        done.Click += (_, _) => window.Close();
        window.ShowDialog();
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
    private static string Precise(double value) => value.ToString("G14", CultureInfo.InvariantCulture);
    internal static string Compact(double value) => value switch
    {
        >= 1e9 => (value / 1e9).ToString("0.#B", CultureInfo.InvariantCulture),
        >= 1e6 => (value / 1e6).ToString("0.#M", CultureInfo.InvariantCulture),
        >= 1e3 => (value / 1e3).ToString("0.#K", CultureInfo.InvariantCulture),
        >= 1 => value.ToString("0.##", CultureInfo.InvariantCulture),
        > 0 and < .00001 => value.ToString("0.#E-0", CultureInfo.InvariantCulture),
        _ => value.ToString("0.#####", CultureInfo.InvariantCulture)
    };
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
