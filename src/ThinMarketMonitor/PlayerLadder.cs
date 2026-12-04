using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace ThinMarketMonitor;

internal sealed class PlayerLadder : DockPanel
{
    private readonly PlayerMarket market;
    private readonly DateTimeOffset started;
    private readonly PlayerVolume volume;
    private readonly PlayerLadderPlot plot;
    private readonly ScrollBar depth = new() { Orientation = Orientation.Vertical, SmallChange = 4, Width = 11 };
    private readonly TextBlock status, volumeColumn, simulationStatus;
    private readonly Button? orders;
    private readonly Button cancel;
    private readonly CheckBox simulate = new() { Content = "Симуляция", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox size;
    private readonly TextBlock sizeUnit;
    private readonly Action<PlayerLadderSettings> save;
    private readonly Action<PlayerSimAction, decimal, decimal> enter;
    private PlayerBookView? view;
    private IEnumerable<PlayerTapeRow> tape = [];
    private long position;
    private PlayerLadderSettings options;

    public PlayerLadder(PlayerMarket source, DateTimeOffset started, PlayerLadderSettings settings,
        Action<PlayerLadderSettings> save, Action pause, Action close,
        Action<PlayerSimAction, decimal, decimal> enter, Action cancelOrder)
    {
        market = source;
        this.started = started;
        this.save = save;
        this.enter = enter;
        volume = new(source);
        options = settings.Normalize();
        if (options.TradeMinimumUnit is { } unit && unit != volume.FilterUnit)
            options = options with { TradeMinimum = 0, LevelMinimum = 0, TradeMinimumUnit = volume.FilterUnit };
        Width = options.Width ?? 282;
        Margin = new(0, 0, 1, 0);
        Background = Terminal.Brush("Plot");
        plot = new(source, options);
        var symbol = new TextBlock { Text = source.Market.Ticker, FontWeight = FontWeights.SemiBold, FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var title = new DockPanel();
        var dismiss = ToolButton("×", $"Закрыть стакан {source.Market.Label}");
        SetDock(dismiss, Dock.Right);
        dismiss.Click += (_, _) => close();
        title.Children.Add(dismiss);
        var settingsButton = ToolButton("⚙", $"Настройки стакана {source.Market.Label}");
        SetDock(settingsButton, Dock.Right);
        settingsButton.Click += (_, _) => EditSettings(settingsButton);
        title.Children.Add(settingsButton);
        if (source.OrderSnapshots)
        {
            orders = ToolButton("Заявки", "Отдельные заявки");
            SetDock(orders, Dock.Right);
            orders.Click += (_, _) => { pause(); ShowOrders(); };
            title.Children.Add(orders);
        }
        title.Children.Add(new Border { Child = Terminal.VenueLogo(source.Market.Venue, 16), Margin = new(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center });
        title.Children.Add(symbol);

        var header = new StackPanel();
        header.Children.Add(title);
        header.Children.Add(new TextBlock { Text = source.Market.Source.Label, Foreground = Terminal.Brush("Muted"),
            Margin = new(0, 3, 0, 0), FontSize = 11 });
        status = new() { Foreground = Terminal.Brush("Muted"), FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new(0, 3, 0, 1), MinHeight = 14 };
        header.Children.Add(status);
        var controls = new DockPanel { LastChildFill = false, Margin = new(0, 3, 0, 0) };
        var group = new ComboBox { ItemsSource = PlayerLadderSettings.Groups.Select(value => $"{value}×").ToArray(),
            SelectedIndex = Array.IndexOf(PlayerLadderSettings.Groups, options.Group), Width = 59, MinHeight = 25,
            ToolTip = "Объединить соседние ценовые уровни с каждой стороны", Margin = new(0, 0, 7, 0) };
        AutomationProperties.SetName(group, "Сжатие стакана");
        group.SelectionChanged += (_, _) =>
        {
            if (group.SelectedIndex < 0) return;
            depth.Value = 0;
            ApplyOptions(options with { Group = PlayerLadderSettings.Groups[group.SelectedIndex] });
        };
        controls.Children.Add(group);
        simulate.ToolTip = "Ask: ЛКМ — лонг по рынку, ПКМ — лимит продажи. Bid: ЛКМ — лимит покупки, ПКМ — шорт по рынку.";
        controls.Children.Add(simulate);
        size = new() { Text = volume.CanShowDollars ? "100" : "1", Width = 51, MinHeight = 25, Margin = new(5, 0, 0, 0),
            Visibility = Visibility.Collapsed, ToolTip = "Размер учебной сделки" };
        AutomationProperties.SetName(size, "Размер учебной сделки");
        controls.Children.Add(size);
        sizeUnit = new() { Text = volume.FilterUnit, Foreground = Terminal.Brush("Muted"), Margin = new(4, 0, 0, 0),
            FontSize = 10, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        controls.Children.Add(sizeUnit);
        simulate.Checked += (_, _) => size.Visibility = sizeUnit.Visibility = Visibility.Visible;
        simulate.Unchecked += (_, _) => size.Visibility = sizeUnit.Visibility = Visibility.Collapsed;
        header.Children.Add(controls);
        var cap = new Border { Child = header, Padding = new(8, 5, 8, 5), Background = Terminal.Brush("Surface"),
            BorderBrush = Terminal.Brush("Outline"), BorderThickness = new(0, 0, 1, 1) };
        SetDock(cap, Dock.Top);
        Children.Add(cap);

        var footer = new DockPanel { Background = Terminal.Brush("Surface"), Margin = new(0, 1, 1, 0) };
        simulationStatus = new() { FontSize = 10, Margin = new(7, 4, 3, 4), TextTrimming = TextTrimming.CharacterEllipsis };
        cancel = ToolButton("Снять", "Снять учебную лимитную заявку");
        SetDock(cancel, Dock.Right);
        cancel.Click += (_, _) => cancelOrder();
        footer.Children.Add(cancel);
        footer.Children.Add(simulationStatus);
        footer.Visibility = Visibility.Collapsed;
        simulate.Checked += (_, _) => footer.Visibility = Visibility.Visible;
        simulate.Unchecked += (_, _) => footer.Visibility = string.IsNullOrEmpty(simulationStatus.Text) ? Visibility.Collapsed : Visibility.Visible;
        SetDock(footer, Dock.Bottom);
        Children.Add(footer);

        var resize = new Thumb { Width = 5, Background = Terminal.Brush("Outline"), Cursor = Cursors.SizeWE,
            ToolTip = "Перетащите для изменения ширины стакана" };
        SetDock(resize, Dock.Right);
        resize.DragDelta += (_, e) => Width = Math.Clamp(Width + e.HorizontalChange, 227, 560);
        resize.DragCompleted += (_, _) => ApplyOptions(options with { Width = Width });
        resize.MouseDoubleClick += (_, _) =>
        {
            ApplyOptions(options with { Width = null });
            Width = 282;
        };
        Children.Add(resize);
        AutomationProperties.SetName(depth, $"Глубина {source.Market.Label}");
        SetDock(depth, Dock.Right);
        Children.Add(depth);
        var columns = new Grid { Margin = new(0, 4, 0, 4) };
        foreach (double part in new[] { .43, .30, .27 }) columns.ColumnDefinitions.Add(new() { Width = new(part, GridUnitType.Star) });
        Caption("Сделки", 0);
        volumeColumn = Caption("", 1);
        Caption($"Цена {source.Market.Quote}", 2);
        UpdateVolumeColumn();
        SetDock(columns, Dock.Top);
        Children.Add(columns);
        AutomationProperties.SetName(plot, $"Стакан и сделки {source.Market.Label}");
        Children.Add(plot);
        plot.SizeChanged += (_, _) => UpdateDepth();
        plot.MouseWheel += (_, e) =>
        {
            if (!depth.IsEnabled) return;
            depth.Value -= Math.Sign(e.Delta) * 4;
            e.Handled = true;
        };
        plot.MouseDown += (_, e) =>
        {
            if (simulate.IsChecked != true)
            {
                if (e.ClickCount == 2 && e.ChangedButton == MouseButton.Left) depth.Value = 0;
                return;
            }
            if (e.ClickCount == 1) e.Handled = TrySimulateAt(e.GetPosition(plot), e.ChangedButton);
        };
        depth.ValueChanged += (_, _) => { plot.Offset = (int)depth.Value; plot.InvalidateVisual(); };
        plot.MouseMove += (_, e) =>
        {
            var point = e.GetPosition(plot);
            string? hint = plot.TradeAt(point) is { } print ? TradeDetail(print) :
                plot.LevelAt(point) is { } row ? LevelDetail(row.Side, row.Level) : null;
            if (!Equals(hint, plot.ToolTip)) plot.ToolTip = hint;
        };

        TextBlock Caption(string label, int column)
        {
            var text = new TextBlock { Text = label, FontSize = 10, Foreground = Terminal.Brush("Muted"),
                Margin = new(6, 0, 3, 0), TextTrimming = TextTrimming.CharacterEllipsis,
                TextAlignment = column == 0 ? TextAlignment.Left : TextAlignment.Right };
            Grid.SetColumn(text, column);
            columns.Children.Add(text);
            return text;
        }
    }

    private static Button ToolButton(string text, string label)
    {
        var button = new Button { Content = text, Padding = new(5, 1, 5, 1), Margin = new(4, 0, 0, 0), ToolTip = label, MinHeight = 24 };
        AutomationProperties.SetName(button, label);
        return button;
    }

    internal int VisiblePrintCount => plot.VisiblePrintCount;
    internal void Fit(double width) => Width = options.Width ?? width;

    internal bool TrySimulateAt(Point point, MouseButton button)
    {
        if (simulate.IsChecked != true || button is not (MouseButton.Left or MouseButton.Right) ||
            plot.LevelAt(point) is not { } row) return false;
        if (!PlayerPanel.TryAmount(size.Text, out decimal amount) || amount <= 0)
        {
            ShowSimulationMessage("Введите объём больше нуля.");
            size.Focus();
        }
        else enter(PlayerSimAction.FromClick(row.Side, button == MouseButton.Right), row.Level.Near, amount);
        return true;
    }

    public void Show(PlayerBookView next, IEnumerable<PlayerTapeRow> prints, long at, PlayerSimMark? mark)
    {
        tape = prints;
        position = at;
        if (!ReferenceEquals(view, next))
        {
            view = next;
            plot.View = next;
            status.Text = next.BookIssue ?? (next.TradeIssue != null ? "Разрыв ленты сделок" : $"L2  {next.Bids.Length} bid / {next.Asks.Length} ask");
            status.Foreground = Terminal.Brush(next.BookIssue != null || next.TradeIssue != null ? "Falling" : "Muted");
            status.ToolTip = string.Join("\n", new[] { market.Detail, next.BookIssue, next.TradeIssue, next.OrderIssue }.Where(s => s != null));
            if (orders != null)
            {
                orders.IsEnabled = next.Orders != null;
                orders.ToolTip = next.OrderIssue ?? $"Снимок заявок в {PlayerPanel.ElapsedLabel(next.OrdersAt)}";
                ToolTipService.SetShowOnDisabled(orders, true);
            }
            UpdateDepth();
        }
        UpdateTape();
        ShowSimulation(mark);
    }

    private void UpdateTape()
    {
        plot.ShowTrades(tape, position);
        plot.InvalidateVisual();
    }

    internal void ShowSimulation(PlayerSimMark? mark)
    {
        plot.Mark = mark;
        simulationStatus.Text = mark?.Text ?? "";
        simulationStatus.ToolTip = mark?.Detail;
        simulationStatus.Foreground = Terminal.Brush(mark?.Side == PlayerSide.Buy ? "Rising" : "Falling");
        cancel.Visibility = mark?.Pending == true ? Visibility.Visible : Visibility.Collapsed;
        ((UIElement)simulationStatus.Parent).Visibility = mark != null || simulate.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        plot.InvalidateVisual();
    }

    internal void ShowSimulationMessage(string message)
    {
        simulationStatus.Text = message;
        simulationStatus.ToolTip = message;
        simulationStatus.Foreground = Terminal.Brush("Falling");
    }

    private void UpdateDepth()
    {
        if (view == null) return;
        depth.Maximum = Math.Max(0, plot.RowCount - plot.VisibleRows);
        depth.ViewportSize = plot.VisibleRows;
        depth.LargeChange = plot.VisibleRows;
        depth.IsEnabled = depth.Maximum > 0;
    }

    private void ApplyOptions(PlayerLadderSettings next)
    {
        options = next.Normalize();
        plot.Options = options;
        UpdateDepth();
        UpdateVolumeColumn();
        UpdateTape();
        save(options);
    }

    private void UpdateVolumeColumn() => volumeColumn.Text = $"Объём {(options.Dollars && volume.CanShowDollars ? "$" : volume.CoinUnit)}";

    private string LevelDetail(BookSide side, PlayerLadderPlot.Level level)
    {
        string prices = level.Far == level.Near ? Number(level.Near) : $"{Number(Math.Min(level.Near, level.Far))}–{Number(Math.Max(level.Near, level.Far))}";
        string detail = $"{side}  {prices} {market.Market.Quote}\nОбъём {Precise(level.Coins)} {volume.CoinUnit}";
        if (volume.CanShowDollars) detail += $"\n{Precise(level.Dollars)} $";
        if (level.Orders is { } count) detail += $"\nЗаявок {count}";
        return detail;
    }

    private string TradeDetail(PlayerTapeRow row)
    {
        var trade = row.Print;
        string side = trade.Side == PlayerSide.Buy ? "Покупка" : trade.Side == PlayerSide.Sell ? "Продажа" : "Сторона неизвестна";
        string detail = $"{side} {Precise(volume.Coins(trade.Price, trade.Size))} {volume.CoinUnit} по {Number(trade.Price)} {market.Market.Quote}";
        if (volume.CanShowDollars) detail += $"\n{Precise(volume.Dollars(trade.Price, trade.Size))} $";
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

    private void EditSettings(Button anchor)
    {
        var popup = new Popup { Placement = PlacementMode.Bottom, PlacementTarget = anchor, StaysOpen = false, AllowsTransparency = true };
        var form = new StackPanel { Width = 298, Margin = new(12) };
        form.Children.Add(new TextBlock { Text = market.Market.Label, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0, 0, 0, 9) });
        var units = new ComboBox { ItemsSource = volume.CanShowDollars ? new[] { $"Монеты ({volume.CoinUnit})", "Доллары ($)" } :
            new[] { volume.CoinUnit }, SelectedIndex = options.Dollars && volume.CanShowDollars ? 1 : 0 };
        Row("Единицы объёма", units);
        if (!volume.CanShowDollars)
            units.ToolTip = "Для этого источника нет подтверждённого пересчёта объёма в доллары.";
        var minimum = Field($"Сделки от, {volume.FilterUnit}", options.TradeMinimum);
        if (market.TradeMinimum > 0)
            minimum.ToolTip = $"В сессии сохранены сделки от {PlayerPanel.AmountLabel(market.TradeMinimum)} {volume.FilterUnit}.";
        var full = Field("Полная полоса, $", options.FullCell, volume.CanShowDollars);
        var first = Field("Объём 1 от, $", options.VolumeOne, volume.CanShowDollars, PlayerLadderPlot.TierOne);
        var second = Field("Объём 2 от, $", options.VolumeTwo, volume.CanShowDollars, PlayerLadderPlot.TierTwo);
        var level = Field($"Объём в стакане от, {volume.FilterUnit}", options.LevelMinimum);
        level.ToolTip = "На строках с меньшим объёмом остаётся цена. Ноль показывает все объёмы.";
        var error = new TextBlock { Foreground = Terminal.Brush("Falling"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        form.Children.Add(error);
        var apply = new Button { Content = "Применить", HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 6, 0, 0) };
        form.Children.Add(apply);
        apply.Click += (_, _) => Apply();
        form.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { popup.IsOpen = false; e.Handled = true; }
            if (e.Key == Key.Enter && Keyboard.FocusedElement is TextBox) { Apply(); e.Handled = true; }
        };
        popup.Child = new Border { Child = form, Background = Terminal.Brush("Surface"), BorderBrush = Terminal.Brush("Outline"),
            BorderThickness = new(1) };
        form.SetValue(TextElement.ForegroundProperty, Terminal.Brush("Text"));
        form.SetValue(TextElement.FontFamilyProperty, Application.Current.FindResource("TerminalFont"));
        popup.IsOpen = true;

        TextBox Field(string label, decimal value, bool enabled = true, Brush? accent = null)
        {
            var input = new TextBox { Text = PlayerPanel.AmountLabel(value), IsEnabled = enabled };
            Row(label, input, accent);
            return input;
        }

        void Row(string label, Control input, Brush? accent = null)
        {
            var row = new DockPanel { Margin = new(0, 0, 0, 6) };
            input.Width = 108;
            input.MinHeight = 26;
            input.Margin = new(8, 0, 0, 0);
            AutomationProperties.SetName(input, label);
            SetDock(input, Dock.Right);
            row.Children.Add(input);
            row.Children.Add(new TextBlock { Text = label, Foreground = accent ?? Terminal.Brush("Text"),
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            form.Children.Add(row);
        }

        void Apply()
        {
            if (!PlayerPanel.TryAmount(minimum.Text, out decimal min) || !PlayerPanel.TryAmount(level.Text, out decimal minLevel) ||
                !PlayerPanel.TryAmount(full.Text, out decimal fill) || fill <= 0 ||
                !PlayerPanel.TryAmount(first.Text, out decimal v1) || !PlayerPanel.TryAmount(second.Text, out decimal v2) ||
                v1 > 0 && v2 > 0 && v2 <= v1)
            {
                error.Text = "Полная полоса больше нуля. Объём 2 выше объёма 1. Ноль отключает порог.";
                error.Visibility = Visibility.Visible;
                return;
            }
            ApplyOptions(options with { Dollars = units.SelectedIndex == 1, TradeMinimum = min, TradeMinimumUnit = volume.FilterUnit,
                FullCell = fill, VolumeOne = v1, VolumeTwo = v2, LevelMinimum = minLevel });
            popup.IsOpen = false;
        }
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
