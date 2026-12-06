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
    private static readonly Geometry GearIcon = Geometry.Parse(
        "F0 M 6.42,2.84 6.59,0.74 9.41,0.74 9.58,2.84 10.54,3.23 12.14,1.87 14.13,3.86 12.77,5.46 13.16,6.42 15.26,6.59 15.26,9.41 13.16,9.58 12.77,10.54 14.13,12.14 12.14,14.13 10.54,12.77 9.58,13.16 9.41,15.26 6.59,15.26 6.42,13.16 5.46,12.77 3.86,14.13 1.87,12.14 3.23,10.54 2.84,9.58 0.74,9.41 0.74,6.59 2.84,6.42 3.23,5.46 1.87,3.86 3.86,1.87 5.46,3.23 Z M 10.4,8 A 2.4,2.4 0 1 0 5.6,8 A 2.4,2.4 0 1 0 10.4,8 Z");
    private readonly PlayerMarket market;
    private readonly PlayerVolume volume;
    private readonly PlayerLadderPlot plot;
    private readonly ScaleTransform bookScale = new();
    private readonly Border header, simulationOverlay;
    private readonly TextBlock simulationStatus;
    private readonly TextBlock positionEntry, positionProfit;
    private readonly Button scale, displayUnit;
    private readonly Button[] workingVolumes = new Button[PlayerLadderSettings.OrderPresetCount];
    private readonly Button? orders;
    private readonly Action<PlayerSetting, PlayerLadderSettings, PlayerSettingScope> save;
    private readonly Action<PlayerSimAction, decimal, decimal> enter;
    private readonly Action<int> cancelOrder;
    private PlayerBookView? view;
    private IEnumerable<PlayerTapeRow> tape = [];
    private long position;
    private PlayerLadderSettings options;
    private PlayerLadderSettings preferences;
    private Point? dragOrigin;
    private Point? panOrigin;
    private int? splitPercent;
    private bool showingSimulationMessage;

    public PlayerLadder(PlayerMarket source, decimal? tick, PlayerLadderSettings settings, PlayerGap[] tapeGaps,
        Action<PlayerSetting, PlayerLadderSettings, PlayerSettingScope> save, Action pause, Action close,
        Action<PlayerSimAction, decimal, decimal> enter, Action<int> cancelOrder, Action closePosition,
        Action<PlayerLadder, PlayerLadder, bool> reorder)
    {
        market = source;
        this.save = save;
        this.enter = enter;
        this.cancelOrder = cancelOrder;
        volume = new(source);
        preferences = settings.Normalize();
        options = OpeningCompression(preferences);
        Background = Terminal.Brush("Plot");
        ClipToBounds = true;
        var layout = new DockPanel { LayoutTransform = bookScale };
        Children.Add(layout);
        plot = new(source, tick, options, tapeGaps);
        var title = new DockPanel();
        var dismiss = ToolButton("×", $"Закрыть стакан {source.Market.Label}");
        SetDock(dismiss, Dock.Right);
        dismiss.Click += (_, _) => close();
        title.Children.Add(dismiss);
        var gear = ToolButton("", $"Настройки стакана {source.Market.Label}");
        gear.Content = new System.Windows.Shapes.Path
        {
            Data = GearIcon, Fill = Terminal.Brush("Text"), Stretch = Stretch.Uniform,
            Width = 14, Height = 14, IsHitTestVisible = false
        };
        gear.Click += (_, _) => EditSettings();
        scale = ToolButton("", "Сжатие стакана", 34);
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
        identity.Children.Add(new TextBlock { Text = PlayerAppearance.Ticker(source.Market), FontWeight = FontWeights.Normal, FontSize = 12,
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
            BorderBrush = Terminal.Brush("Outline"), BorderThickness = new(0, 0, 0, 1) };
        SetDock(header, Dock.Top);
        layout.Children.Add(header);
        layout.SizeChanged += (_, _) =>
        {
            double buttonWidth = Math.Clamp(layout.ActualWidth * .30, 7, 17);
            dismiss.Width = buttonWidth;
            product.Visibility = layout.ActualWidth >= 80 ? Visibility.Visible : Visibility.Collapsed;
            if (orders != null) orders.Visibility = layout.ActualWidth >= 95 ? Visibility.Visible : Visibility.Collapsed;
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

        var body = new DockPanel();
        AutomationProperties.SetName(plot, $"Стакан {source.Market.Label}");
        var simulation = new DockPanel { Background = Terminal.Brush("Surface") };
        var positionBar = new Grid();
        positionBar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        positionBar.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        positionBar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        positionEntry = PositionCell();
        simulationStatus = PositionCell();
        positionProfit = PositionCell();
        AutomationProperties.SetName(positionEntry, "Средняя цена входа");
        AutomationProperties.SetName(simulationStatus, "Размер учебной позиции");
        AutomationProperties.SetName(positionProfit, "Общий PnL учебной сделки");
        Grid.SetColumn(simulationStatus, 1);
        Grid.SetColumn(positionProfit, 2);
        positionBar.Children.Add(positionEntry);
        positionBar.Children.Add(simulationStatus);
        positionBar.Children.Add(positionProfit);
        simulation.Children.Add(positionBar);
        simulationOverlay = new() { Child = simulation, Background = Terminal.Brush("Surface"), BorderBrush = Terminal.Brush("Outline"),
            BorderThickness = new(0, 1, 0, 0),
            Visibility = Visibility.Collapsed };
        SetDock(simulationOverlay, Dock.Bottom);
        body.Children.Add(simulationOverlay);
        var viewport = new Grid();
        viewport.Children.Add(plot);
        displayUnit = ToolButton("", "Монеты / доллары", 30);
        displayUnit.IsEnabled = volume.CanShowDollars;
        displayUnit.Click += (_, _) => save(PlayerSetting.Dollars, options with { Dollars = !options.Dollars }, PlayerSettingScope.Instrument);
        var toolbar = new StackPanel();
        foreach (var button in new[] { gear, displayUnit, scale })
        {
            button.Width = 32;
            button.Margin = new(0, 0, 0, 1);
            toolbar.Children.Add(button);
        }
        viewport.Children.Add(new Border { Background = Terminal.Brush("Surface"), BorderBrush = Terminal.Brush("Outline"),
            BorderThickness = new(1), CornerRadius = new(5), Margin = new(3), Padding = new(1),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Child = toolbar });
        var sizes = new StackPanel();
        AutomationProperties.SetName(sizes, "Рабочие объёмы");
        for (int i = 0; i < workingVolumes.Length; i++)
        {
            int slot = i;
            var button = ToolButton("", $"Рабочий объём {i + 1}", 50);
            button.Margin = new(0, 0, 0, 1);
            button.Click += (_, _) => SelectWorkingVolume(slot);
            var edit = new MenuItem { Header = "Настроить рабочие объёмы" };
            edit.Click += (_, _) => EditSettings(PlayerOptionsSection.Trading);
            button.ContextMenu = new ContextMenu();
            button.ContextMenu.Items.Add(edit);
            workingVolumes[i] = button;
            sizes.Children.Add(button);
        }
        viewport.Children.Add(new Border { Background = Terminal.Brush("Surface"), BorderBrush = Terminal.Brush("Outline"),
            BorderThickness = new(1), CornerRadius = new(5), Margin = new(3), Padding = new(1),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Child = sizes });
        plot.SizeChanged += (_, _) => ResizeToolbar();
        body.Children.Add(viewport);
        layout.Children.Add(body);

        plot.MouseWheel += (_, e) =>
        {
            plot.Pan(Math.Sign(e.Delta) * options.ScrollRows);
            e.Handled = true;
        };
        plot.MouseDown += (_, e) =>
        {
            var point = e.GetPosition(plot);
            plot.Focus();
            if (e.ChangedButton == MouseButton.Left && TryCancelAt(point))
            {
                e.Handled = true;
                return;
            }
            if (e.ChangedButton == MouseButton.Left && plot.OverDivider(point))
            {
                splitPercent = options.TapePercent;
                plot.Hover(null);
                plot.CaptureMouse();
                e.Handled = true;
                return;
            }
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
            if (splitPercent is { } percent)
            {
                splitPercent = null;
                plot.ReleaseMouseCapture();
                if (options.TapePercent != percent) save(PlayerSetting.TapePercent, options with { TapePercent = percent },
                    PlayerSettingScope.Instrument);
                return;
            }
            if (panOrigin == null) return;
            panOrigin = null;
            plot.ReleaseMouseCapture();
        };
        plot.LostMouseCapture += (_, _) =>
        {
            panOrigin = null;
            splitPercent = null;
            plot.PreviewTapeWidth(null);
        };
        plot.MouseLeave += (_, _) => plot.Hover(null);
        plot.MouseMove += (_, e) =>
        {
            var point = e.GetPosition(plot);
            if (splitPercent.HasValue)
            {
                splitPercent = (int)Math.Clamp(Math.Round(point.X * 100 / Math.Max(1, plot.ActualWidth)), 15, 80);
                plot.PreviewTapeWidth(splitPercent);
                ResizeToolbar();
                return;
            }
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
            bool divider = plot.OverDivider(point);
            plot.Cursor = plot.LimitAt(point) != null ? Cursors.Hand : divider ? Cursors.SizeWE :
                plot.OverTape(point) ? Cursors.ScrollNS : Cursors.Arrow;
            plot.Hover(divider ? null : point);
        };
        PreviewKeyDown += (_, e) =>
        {
            if (options.ClosePositionShortcut?.Matches(e) != true) return;
            closePosition();
            e.Handled = true;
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
        UpdateBookScale();
        UpdateScale();
        UpdateWorkingVolumes();

        void ResizeToolbar()
        {
            double width = Math.Clamp(plot.TapeWidth - 10, 14, 32);
            foreach (var button in toolbar.Children.OfType<Button>()) button.Width = width;
            foreach (var button in workingVolumes) button.Width = Math.Clamp(plot.TapeWidth - 10, 14, 54);
        }
    }

    private static Button ToolButton(string text, string label, double width = 17)
    {
        var button = new Button { Content = text, Padding = new(0), Width = width, MinHeight = 19,
            Margin = new(2, 0, 0, 0), ToolTip = label, FontSize = 10,
            BorderThickness = new(0), Background = Brushes.Transparent };
        AutomationProperties.SetName(button, label);
        return button;
    }

    private static TextBlock PositionCell() => new()
    {
        FontSize = 10, FontWeight = FontWeights.Normal, Padding = new(4, 3, 4, 3), TextTrimming = TextTrimming.CharacterEllipsis
    };

    internal int VisiblePrintCount => plot.VisiblePrintCount;
    internal decimal? CatalogTick { set { plot.CatalogTick = value; UpdateScale(); } }

    internal bool TryCancelAt(Point point)
    {
        if (plot.LimitAt(point) is not { } id) return false;
        cancelOrder(id);
        return true;
    }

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

    public void RefreshPreferences(PlayerLadderSettings next, PlayerSetting? edited = null)
    {
        // A book opens at 1×. Keep its active compression through unrelated preference edits.
        var previous = preferences;
        preferences = next;
        ApplyOptions(next with
        {
            Aggregation = edited == PlayerSetting.Aggregation || previous.Aggregation != next.Aggregation
                ? next.Aggregation : options.Aggregation,
            Group = edited == PlayerSetting.Group || previous.Group != next.Group ? next.Group : options.Group,
            Percent = edited == PlayerSetting.Percent || previous.Percent != next.Percent ? next.Percent : options.Percent
        });
    }

    public void ResetOpeningCompression() => ApplyOptions(OpeningCompression(options));

    private static PlayerLadderSettings OpeningCompression(PlayerLadderSettings settings) =>
        settings with { Aggregation = PlayerAggregation.Ticks, Group = 1 };

    private void ApplyOptions(PlayerLadderSettings next)
    {
        if (next == options) return;
        options = next;
        UpdateBookScale();
        plot.ShowBook(view, options);
        UpdateScaleChoices();
        UpdateScale();
        UpdateWorkingVolumes();
        UpdateTape();
        ShowSimulation(plot.Mark, refresh: true);
    }

    private void UpdateBookScale() => bookScale.ScaleX = bookScale.ScaleY = options.BookScale / 100d;

    private void SelectWorkingVolume(int slot)
    {
        PlayerAmountUnit unit = volume.Unit(options.OrderUnit);
        decimal amount = options.WorkingVolumes(unit)[slot];
        if (unit == PlayerAmountUnit.Dollars) save(PlayerSetting.OrderDollars, options with { OrderDollars = amount }, PlayerSettingScope.Instrument);
        else save(PlayerSetting.OrderCoins, options with { OrderCoins = amount }, PlayerSettingScope.Instrument);
    }

    private void UpdateWorkingVolumes()
    {
        PlayerAmountUnit unit = volume.Unit(options.OrderUnit);
        bool dollars = unit == PlayerAmountUnit.Dollars;
        var presets = options.WorkingVolumes(unit);
        decimal active = dollars ? options.OrderDollars : options.OrderCoins;
        for (int i = 0; i < workingVolumes.Length; i++)
        {
            var button = workingVolumes[i];
            string amount = PlayerAppearance.Amount((double)presets[i]);
            button.Content = new Viewbox { StretchDirection = StretchDirection.DownOnly, Margin = new(2, 0, 2, 0),
                Child = new TextBlock { Text = dollars ? "$" + amount : amount } };
            button.Background = presets[i] == active ? Terminal.Brush("AccentSurface") : Brushes.Transparent;
            button.IsEnabled = !dollars || volume.CanShowDollars;
            button.ToolTip = $"{PlayerLadder.Number(presets[i])} {volume.Label(unit)}";
            AutomationProperties.SetItemStatus(button, presets[i] == active ? "Выбран" : "");
        }
    }

    private void UpdateScale()
    {
        if (positionEntry.FontFamily != plot.BookFont)
            positionEntry.FontFamily = simulationStatus.FontFamily = positionProfit.FontFamily = plot.BookFont;
        displayUnit.Content = options.Dollars && volume.CanShowDollars ? "$" : "М";
        scale.Content = options.Aggregation == PlayerAggregation.Ticks ? $"{options.Group}×" : $"{Number(options.Percent)}%";
        scale.ToolTip = options.Aggregation == PlayerAggregation.Percent ? "Глубина каждой стороны" :
            plot.Step > 0 ? $"Шаг цены {Number(plot.Step)} {market.Market.Quote}" : "Сжатие стакана";
    }

    private void UpdateScaleChoices()
    {
        var menu = new ContextMenu { Placement = PlacementMode.Bottom, PlacementTarget = scale, MaxHeight = 420 };
        bool percent = options.Aggregation == PlayerAggregation.Percent;
        AddChoices(menu.Items, percent);
        var alternate = new MenuItem { Header = percent ? "Кратность ×" : "Глубина %" };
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
                    if (options.Aggregation != mode || preferences.Aggregation != mode)
                        save(PlayerSetting.Aggregation, options with { Aggregation = mode }, PlayerSettingScope.Instrument);
                    if (asPercent) save(PlayerSetting.Percent, options with { Percent = value }, PlayerSettingScope.Instrument);
                    else save(PlayerSetting.Group, options with { Group = (int)value }, PlayerSettingScope.Instrument);
                };
                items.Add(item);
            }
        }
    }

    private void UpdateTape()
    {
        plot.ShowTrades(tape, position);
    }

    private void ShowSimulation(PlayerSimMark? mark, bool refresh)
    {
        if (Equals(plot.Mark, mark) && !refresh && !showingSimulationMessage) return;
        showingSimulationMessage = false;
        plot.Mark = mark;
        simulationStatus.Foreground = Terminal.Brush("Text");
        positionEntry.Visibility = positionProfit.Visibility = mark?.Position == null ? Visibility.Collapsed : Visibility.Visible;
        if (mark?.Position is { } open)
        {
            string size = options.Dollars && open.Dollars is { } dollars ? $"{PlayerAppearance.Amount(dollars)} $" :
                $"{PlayerAppearance.Amount(open.Coins)} {volume.CoinUnit}";
            positionEntry.Text = PlayerAppearance.Price(open.Entry, options);
            simulationStatus.Text = size;
            simulationStatus.TextAlignment = TextAlignment.Center;
            simulationStatus.Background = Terminal.Brush(open.Side == PlayerSide.Buy ? "RequiredSurface" : "ExcludedSurface");
            positionProfit.Text = open.Profit is { } profit ? SignedProfit(profit, open.ProfitUnit) : "—";
            positionProfit.Foreground = Terminal.Brush(open.Profit switch { > 0 => "Rising", < 0 => "Falling", _ => "Muted" });
        }
        else
        {
            simulationStatus.Text = mark?.Pending == true ? mark.Text : "";
            simulationStatus.TextAlignment = TextAlignment.Left;
            simulationStatus.Background = Brushes.Transparent;
        }
        simulationOverlay.Visibility = mark?.Position != null ? Visibility.Visible : Visibility.Collapsed;
        plot.InvalidateVisual();
    }

    internal void ShowSimulation(PlayerSimMark? mark) => ShowSimulation(mark, refresh: false);

    internal void ShowSimulationMessage(string message)
    {
        if (plot.Mark?.Position != null) return;
        showingSimulationMessage = true;
        simulationStatus.Text = message;
        simulationStatus.Foreground = Terminal.Brush("Falling");
        simulationOverlay.Visibility = Visibility.Visible;
    }

    private static string SignedProfit(double value, string unit)
    {
        double amount = Math.Abs(value);
        string text = PlayerAppearance.Amount(amount);
        return $"{(text == "0" ? "" : value > 0 ? "+" : "−")}{text} {unit}";
    }

    private void EditSettings(PlayerOptionsSection? section = null)
    {
        var content = new DockPanel { Margin = new(12) };
        var done = new Button { Content = "Готово", HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 8, 0, 0),
            Style = Terminal.Style("PrimaryButton"), IsCancel = true };
        SetDock(done, Dock.Bottom);
        content.Children.Add(done);
        content.Children.Add(new ScrollViewer { Content = new PlayerOptionsEditor(options, market.Market.Source, save, section),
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
