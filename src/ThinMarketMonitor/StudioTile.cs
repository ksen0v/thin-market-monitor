using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace ThinMarketMonitor;

public partial class MainWindow
{
    private sealed partial class Studio
    {
        private sealed record Entry(Market Market, double? Amount, double? Change, string Time = "",
            string Window = "", BookmarkColor? Bookmark = null)
        {
            public Brush? BookmarkFill => Bookmark is { } color ? OverviewPanel.ColorBrush(color) : null;
            public Brush BookmarkBrush => BookmarkFill ?? Terminal.Brush("Muted");
            public string Ticker => Market.Ticker;
            public ImageSource Logo => Terminal.VenueLogoSource(Market.Venue);
            public string Venue => Market.Venue.Label();
            public string Money => Amount is double n ? ChartVolume.CompactUsd(n) : "—";
            public string Percent => Change == null ? "—" : $"{Change:+0.##;-0.##;0}%";
            public Brush Tint => Terminal.Brush(Change > 0 ? "Rising" : Change < 0 ? "Falling" : "Muted");
        }

        private sealed partial class Tile : IDisposable
        {
            private readonly Studio desk;
            private MainWindow Host => desk.host;
            public TileOptions Options { get; }
            private TileKind Kind => Options.Kind;
            public Border Root { get; } = new() { Background = Terminal.Brush("Plot"), BorderBrush = Terminal.Brush("Outline"),
                BorderThickness = new Thickness(1), ClipToBounds = true };
            public ChartCell? Chart { get; }
            private readonly DataGrid table = new()
            {
                IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false, CanUserReorderColumns = false,
                Background = Terminal.Brush("Plot"), RowStyle = Terminal.Style("OverviewRow"),
                FontSize = 11, CellStyle = Terminal.Style("StudioCell"), ColumnHeaderStyle = Terminal.Style("OverviewColumnHeader"),
                BorderThickness = new Thickness(0), HeadersVisibility = DataGridHeadersVisibility.Column,
                GridLinesVisibility = DataGridGridLinesVisibility.None, AlternationCount = 2,
                SelectionMode = DataGridSelectionMode.Single, RowHeight = 32, EnableRowVirtualization = true
            };
            private readonly TextBlock status = Terminal.Copy("");
            private readonly ObservableCollection<Entry> history = [];
            private readonly SignalCooldown cooldown = new(TimeProvider.System);
            private readonly CancellationTokenSource lifetime = new();
            private MarketStreams? feed;
            private DensityMonitor? depth;
            private readonly DensityOptions densityOptions = new();
            private readonly DensityPanel? board;
            public DensityLevel[] Levels { get; private set; } = [];
            private Market[] markets = [];
            private Dictionary<string, MarketSnapshot> snapshots = [];
            private long refresh;
            private bool busy, awaitingCatalogs;
            private int generation;

            public Tile(Studio owner, TileOptions options)
            {
                desk = owner;
                Options = options;
                var body = new DockPanel();
                var header = new DockPanel { Background = Terminal.Brush("Surface"), MinHeight = 31 };
                DockPanel.SetDock(header, Dock.Top);
                body.Children.Add(header);
                var close = Button("×", () => desk.Close(this), "Закрыть панель");
                DockPanel.SetDock(close, Dock.Right);
                header.Children.Add(close);
                if (Kind != TileKind.Chart)
                {
                    var edit = Terminal.IconButton("settings-nav", "Настройки панели");
                    edit.Click += (_, _) => Edit();
                    DockPanel.SetDock(edit, Dock.Right);
                    header.Children.Add(edit);
                }
                var title = new Grid { Children = { new TextBlock { Text = Kind == TileKind.Chart ? "  ⠿" : "  ⠿  "+Title(Kind), VerticalAlignment = VerticalAlignment.Center,
                    FontWeight = FontWeights.SemiBold }, status } };
                status.HorizontalAlignment = HorizontalAlignment.Right;
                status.VerticalAlignment = VerticalAlignment.Center;
                status.FontSize = 10;
                status.Margin = new Thickness(110,0,6,0);
                status.TextTrimming = TextTrimming.CharacterEllipsis;
                header.Children.Add(title);
                Drag(title, false);
                var corner = new Grid { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                    Width = 16, Height = 16, Children = { new TextBlock { Text = "◢", Foreground = Terminal.Brush("Muted") } } };
                Drag(corner, true);
                var bottom = new Grid { VerticalAlignment = VerticalAlignment.Bottom, Height = 6, Margin = new Thickness(0,0,16,0) };
                var right = new Grid { HorizontalAlignment = HorizontalAlignment.Right, Width = 6, Margin = new Thickness(0,0,0,16) };
                Drag(bottom,true,heightOnly:true);
                Drag(right,true,widthOnly:true);
                Root.Child = new Grid { Children = { body,bottom,right,corner } };
                Root.PreviewMouseDown += (_, _) => Panel.SetZIndex(Root, ++desk.z);
                Panel.SetZIndex(Root, ++desk.z);
                if (Kind == TileKind.Chart)
                {
                    var config = new Settings { OverviewIndicators = options.Indicators ?? ChartIndicatorOptions.Default,
                        ChartDrawings = desk.Config.ChartDrawings, ChartMagnet = desk.Config.ChartMagnet,
                        ChartPaneWeights = desk.Config.ChartPaneWeights };
                    var features = new ChartFeatures(config, Host.api, s => Host.catalogs.GetValueOrDefault(s),
                        () => { options.Indicators = config.OverviewIndicators; Host.Save(); });
                    Chart = new ChartCell(Host.api, 0, null, Host.Save, () => ++Host.order, () => desk.Config.Ruler,
                        () => desk.Config.FrameButtons, features, compact: true, tileHeader:title, allowReplay:true) { PlotHeight = double.NaN };
                    Chart.SetFrame(options.Frame);
                    Chart.FrameChanged += f => { options.Frame = f; Host.Save(); };
                    Chart.OpenInColibri += m => Host.colibri.Open(m);
                    Host.BindPriceAlerts(Chart);
                    body.Children.Add(Chart);
                    Chart.Activate(true);
                    return;
                }
                if (Kind == TileKind.Depth)
                {
                    board = new DensityPanel(densityOptions,Edit,_=>Edit(),_=>{},m=>Host.colibri.Open(m),Configure,
                        desk.Select, m => { if (Options.Hover || m == null) desk.Hover(m); });
                    body.Children.Add(board);
                    return;
                }
                body.Children.Add(table);
                table.PreviewMouseDown += (_,e) =>
                {
                    if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject source) return;
                    for (DependencyObject? node = source; node != null && node != table; node = VisualTreeHelper.GetParent(node))
                    {
                        if (node is ButtonBase || node is not Visual) return;
                        if (node is not DataGridRow { Item: Entry row }) continue;
                        desk.Select(row.Market);
                        return;
                    }
                };
                table.CanUserSortColumns = Kind == TileKind.Coins;
                if (Kind == TileKind.Moves)
                {
                    table.HeadersVisibility = DataGridHeadersVisibility.None;
                    table.FontSize = 13;
                    table.RowHeight = 42;
                    Column("","Time",48);
                    Column("","Ticker",92,link:true);
                    table.Columns.Add(new LogoColumn(null));
                    Column("","Money",62);
                    Column("","Percent",58);
                    Column("","Window",38);
                    table.Columns.Add(new LogoColumn(m =>
                    {
                        if (desk.Config.ColibriEnabled) Host.colibri.Open(m);
                        else status.Text = "Включите Colibri";
                    }));
                    if (!desk.histories.TryGetValue(options,out var saved)) desk.histories[options] = saved = [];
                    history = saved;
                    table.ItemsSource = history;
                    table.Loaded += (_,_) => { if (table.Items.Count > 0) table.ScrollIntoView(table.Items[table.Items.Count-1]); };
                }

                if (Kind == TileKind.Coins)
                {
                    table.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
                    Options.CoinBookmarks ??= new(StringComparer.Ordinal);
                    if (Options.CoinBookmarkFilter is { } filter && !Enum.IsDefined(filter))
                        Options.CoinBookmarkFilter = null;
                    Column("Монета","Ticker",87,link:true);
                    Column("Биржа","Venue",68);
                    Column("24 ч $","Money",61,"Amount");
                    Column("24 ч %","Percent",64,"Change");
                    table.Sorting += (_,e) =>
                    {
                        e.Handled = true;
                        Options.Descending = Options.Sort != e.Column.SortMemberPath || !Options.Descending;
                        Options.Sort = e.Column.SortMemberPath;
                        Sort();
                        Host.Save();
                    };
                }
                SizeColumns();
            }

            private sealed class LogoColumn : DataGridColumn
            {
                private readonly Action<Market>? open;
                public LogoColumn(Action<Market>? open)
                {
                    this.open = open;
                    Width = new DataGridLength(open == null ? 26 : 32);
                    CanUserResize = false;
                }

                protected override FrameworkElement GenerateElement(DataGridCell cell, object dataItem)
                {
                    if (open == null)
                    {
                        var image = new Image { Width = 17, Height = 17 };
                        image.SetBinding(Image.SourceProperty,new Binding(nameof(Entry.Logo)));
                        image.SetBinding(ToolTipProperty,new Binding("Market.Source.Label"));
                        return image;
                    }
                    var button = new Button { Style = Terminal.Style("IconButton"), Content = Terminal.AssetLogo("colibri",17),
                        Padding = new Thickness(0), Width = 25, ToolTip = "Открыть в Colibri" };
                    button.Click += (_,_) => { if (button.DataContext is Entry row) open(row.Market); };
                    return button;
                }

                protected override FrameworkElement GenerateEditingElement(DataGridCell cell, object dataItem) =>
                    GenerateElement(cell,dataItem);
            }

            internal void CheckLayout()
            {
                if (Chart == null && board == null)
                {
                    var testMarket = Kind == TileKind.Coins ? new Market(Venue.Binance,"BTCUSDT","BTC","USDT")
                        : new Market(Venue.KuCoin,"ETH-USDT","ETH","USDT");
                    if (Kind == TileKind.Moves)
                    {
                        var stock = testMarket with { Identifiers = new(Kinds: MarketKind.StockOrFund) };
                        var index = testMarket with { Identifiers = new(Kinds: MarketKind.Index) };
                        Options.HideStocksAndFunds = true;
                        Configure();
                        foreach (var m in new[] { stock, index, testMarket }) history.Add(new Entry(m,null,null));
                        if (table.Items.Count != 1 || ((Entry)table.Items[0]).Market != testMarket)
                            throw new InvalidOperationException("Movement stock filter failed.");
                        Options.HideStocksAndFunds = false;
                        Configure();
                        if (table.Items.Count != 3) throw new InvalidOperationException("Movement history was lost.");
                        history.Clear();
                    }
                    if (Kind == TileKind.Coins)
                    {
                        var otherVenue = new Market(Venue.KuCoin, "BTC-USDT", "BTC", "USDT");
                        markets = [testMarket, otherVenue];
                        Options.CoinBookmarks[testMarket.Key] = BookmarkColor.Blue;
                        Options.CoinBookmarkFilter = BookmarkColor.Blue;
                        Fill();
                        var saved = Settings.Deserialize(System.Text.Json.JsonSerializer.Serialize(desk.Config))
                            .Desks[desk.Config.DeskIndex].Tiles.Single(tile => tile.Kind == TileKind.Coins);
                        if (table.Items.Count != 1 || table.Items[0] is not Entry { Bookmark: BookmarkColor.Blue } entry ||
                            entry.Market.Key != testMarket.Key || saved.CoinBookmarkFilter != BookmarkColor.Blue ||
                            saved.CoinBookmarks.GetValueOrDefault(testMarket.Key) != BookmarkColor.Blue)
                            throw new InvalidOperationException("Workspace coin bookmarks did not filter or persist.");
                        Options.CoinBookmarkFilter = null;
                        Fill();
                        if (table.Items.Count != 2) throw new InvalidOperationException("Clearing the flag filter did not restore all markets.");
                        Options.CoinBookmarks.Clear();
                    }
                    table.ItemsSource = new[] { new Entry(testMarket,1500000,2.1,"12:00","1m") };
                    Root.UpdateLayout();
                    if (Kind == TileKind.Moves && (table.HeadersVisibility != DataGridHeadersVisibility.None ||
                        table.Columns[2].GetCellContent(table.Items[0]) is not Image { Source: not null } ||
                        table.Columns[6].GetCellContent(table.Items[0]) is not System.Windows.Controls.Button))
                        throw new InvalidOperationException("Movement icons are missing.");
                    double columnsWidth = table.Columns.Sum(c => c.ActualWidth);
                    if (table.ActualWidth > 0 && columnsWidth > table.ActualWidth + 1)
                        throw new InvalidOperationException($"{Kind} columns exceed the panel width ({columnsWidth:F1} > {table.ActualWidth:F1}).");
                    void Click(FrameworkElement element) => element.RaiseEvent(new MouseButtonEventArgs(
                        Mouse.PrimaryDevice,0,MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent });
                    if (Kind == TileKind.Moves)
                    {
                        Click(table.Columns[6].GetCellContent(table.Items[0]));
                        if (desk.Charts.Single().Instrument?.Key == testMarket.Key)
                            throw new InvalidOperationException("Colibri click changed the chart.");
                    }
                    Click(table.Columns[Kind == TileKind.Moves ? 3 : 0].GetCellContent(table.Items[0]));
                    if (desk.Charts.Single().Instrument?.Key != testMarket.Key)
                        throw new InvalidOperationException("Row click did not select the exact market.");
                    if (table.ItemContainerGenerator.ContainerFromIndex(0) == null)
                        throw new InvalidOperationException("Workspace row was not displayed.");
                }
                if (Kind != TileKind.Chart)
                {
                    Edit();
                    desk.popup.Child.UpdateLayout();
                }
            }

            internal double InitialWidth()
            {
                if (Chart != null) return 380;
                if (board != null) return 345;
                var sample = new TextBlock { FontFamily = table.FontFamily, FontSize = table.FontSize };
                double Measure(string text)
                {
                    sample.Text = text;
                    sample.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
                    return Math.Ceiling(sample.DesiredSize.Width)+10;
                }
                awaitingCatalogs = Options.Sources.Any(s => Host.catalogs.GetValueOrDefault(s)?.HasSnapshot != true);
                Options.TickerWidth = markets.Select(m=>m.Ticker).Distinct().DefaultIfEmpty("1000PEPE/USDT").Max(Measure);
                SizeColumns();
                double scrollbarWidth = Kind == TileKind.Coins ? 0 : SystemParameters.VerticalScrollBarWidth;
                return table.Columns.Sum(c => c.Width.Value) + scrollbarWidth + 6;
            }

            private void SizeColumns()
            {
                if (Options.TickerWidth <= 0) return;
                var sample = new TextBlock { FontFamily = table.FontFamily, FontSize = table.FontSize };
                foreach (var column in table.Columns.OfType<DataGridTextColumn>())
                {
                    var path = ((Binding)column.Binding).Path.Path;
                    sample.Text = path switch
                    {
                        "Time" => "23:59", "Money" => "999.99M", "Percent" => "+999.99%",
                        "Window" => "3599s", "Venue" => "Hyperliquid", _ => ""
                    };
                    sample.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
                    double needed = path == "Ticker" ? Options.TickerWidth + (column is CoinColumn ? CoinFlagWidth : 0)
                        : Math.Ceiling(sample.DesiredSize.Width)+10;
                    column.Width = new DataGridLength(Math.Max(column.MinWidth,needed),DataGridLengthUnitType.Star);
                }
            }

            private void Drag(Grid target, bool resize, bool heightOnly = false, bool widthOnly = false)
            {
                var thumb = new Thumb { Cursor = heightOnly ? Cursors.SizeNS : widthOnly ? Cursors.SizeWE : resize ? Cursors.SizeNWSE : Cursors.SizeAll, Opacity = 0 };
                target.Children.Add(thumb);
                Point origin = default;
                Rect initial = default;
                thumb.DragStarted += (_,_) =>
                {
                    if (!heightOnly) awaitingCatalogs = false;
                    origin = Mouse.GetPosition(desk.canvas);
                    initial = Options.Bounds(desk.canvas.ActualWidth, desk.canvas.ActualHeight);
                };
                thumb.DragDelta += (_,_) =>
                {
                    double w = desk.canvas.ActualWidth, h = desk.canvas.ActualHeight;
                    if (w*h == 0) return;
                    var delta = Mouse.GetPosition(desk.canvas) - origin;
                    var neighbors = desk.Current.Magnet
                        ? desk.tiles.Where(t => t != this).Select(t => t.Options.Bounds(w,h)).Append(new Rect(0,0,w,h)).ToArray()
                        : [];
                    var next = TileOptions.DragBounds(initial,delta,resize,w,h,neighbors);
                    Options.X = next.Left/w;
                    Options.Y = next.Top/h;
                    if (!heightOnly) Options.W = next.Width/w;
                    if (!widthOnly) Options.H = next.Height/h;
                    Layout();
                };
                thumb.DragCompleted += (_,_) => Host.Save();
            }

            public void Layout()
            {
                var r = Options.Bounds(desk.canvas.ActualWidth, desk.canvas.ActualHeight);
                Canvas.SetLeft(Root,r.X);
                Canvas.SetTop(Root,r.Y);
                Root.Width = r.Width;
                Root.Height = r.Height;
            }

            private void Column(string label, string field, double width, string? sort = null, bool link = false)
            {
                var style = new Style(typeof(TextBlock));
                var binding = new Binding(field);
                if (field == "Percent") style.Setters.Add(new Setter(TextBlock.ForegroundProperty, new Binding("Tint")));
                if (link)
                {
                    style.Setters.Add(new Setter(TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromRgb(66,183,246))));
                    style.Setters.Add(new Setter(CursorProperty, Cursors.Hand));
                    style.Setters.Add(new Setter(ToolTipProperty, new Binding("Market.Label")));
                    if (field == "Ticker")
                    {
                        style.Setters.Add(new EventSetter(MouseEnterEvent, new MouseEventHandler((s,_) =>
                        {
                            if ((Kind == TileKind.Coins || Options.Hover) && ((TextBlock)s).DataContext is Entry row)
                                desk.Hover(row.Market);
                        })));
                        style.Setters.Add(new EventSetter(MouseLeaveEvent, new MouseEventHandler((_,_) => desk.Hover(null))));
                    }
                }
                bool bookmarkColumn = Kind == TileKind.Coins && field == nameof(Entry.Ticker);
                DataGridTextColumn column = bookmarkColumn ? new CoinColumn(this) : new DataGridTextColumn();
                double minimum = bookmarkColumn ? width + CoinFlagWidth : width;
                column.Header = bookmarkColumn ? CoinHeader(label) : label;
                column.Binding = binding;
                column.SortMemberPath = sort ?? field;
                column.ElementStyle = style;
                column.MinWidth = minimum;
                column.Width = new(minimum, DataGridLengthUnitType.Star);
                table.Columns.Add(column);
            }

            private void Sort()
            {
                var order = Options.Descending ? ListSortDirection.Descending : ListSortDirection.Ascending;
                foreach (var c in table.Columns) c.SortDirection = c.SortMemberPath == Options.Sort ? order : null;
                using var defer = table.Items.DeferRefresh();
                table.Items.SortDescriptions.Clear();
                table.Items.SortDescriptions.Add(new(Options.Sort,order));
                if (Options.Sort != "Ticker") table.Items.SortDescriptions.Add(new("Ticker", ListSortDirection.Ascending));
            }

            public void Assign(Market m)
            {
                if (Chart == null || m.Key == Chart.Instrument?.Key) return;
                Options.MarketKey = m.Key;
                Chart.Assign(m,false);
            }

            public void Configure()
            {
                if (Chart != null)
                {
                    Chart.SetColibriEnabled(desk.Config.ColibriEnabled);
                    if (Chart.HasMarket) return;
                    var market = Options.MarketKey == null ? desk.selected :
                        Host.catalogs.Values.SelectMany(c => c.Markets).FirstOrDefault(m => m.Key == Options.MarketKey);
                    if (market != null) Assign(market);
                    return;
                }
                if (Kind == TileKind.Depth)
                {
                    var opts = densityOptions;
                    opts.Venues.Clear();
                    opts.Blacklist = desk.Config.Densities.Blacklist;
                    foreach (var source in Options.Sources)
                    {
                        opts.SetSourceRule(source, ListingRule.Require);
                        opts.Venues[source.Venue] = opts.Venues[source.Venue] with { SmallUsd = Options.Minimum,
                            LargeUsd = Options.Minimum*5, MaxDistance = Options.Distance, MinSeconds = Options.Age };
                    }
                    (depth ??= new(Host.api)).Configure(opts,Host.catalogs);
                    return;
                }
                markets = Options.Sources.Distinct().SelectMany(s => Host.catalogs.GetValueOrDefault(s)?.Markets ?? [])
                    .Where(m => Kind != TileKind.Moves ||
                        (Options.Quote.Length == 0 || m.Quote == Options.Quote) && m.Streaming &&
                        Options.AllowsMovement(m) && desk.Config.ShowsSignalMarket(m))
                    .DistinctBy(m => m.Key).ToArray();
                if (awaitingCatalogs && desk.canvas.ActualWidth > 0)
                {
                    double width = desk.canvas.ActualWidth;
                    Options.W = Math.Min(1,Math.Max(Options.W,InitialWidth()/width));
                    Options.X = Math.Min(Options.X,1-Options.W);
                    Layout();
                    Host.Save();
                }
                generation++;
                refresh = 0;
                status.Text = markets.Length == 0 ? "Нет рынков" : "";
                if (Kind == TileKind.Coins) Fill();
                else
                {
                    if (Options.HideStocksAndFunds != (table.Items.Filter != null))
                        table.Items.Filter = Options.HideStocksAndFunds ? item => item is Entry row && Options.AllowsMovement(row.Market) : null;
                    var price = Options.Prices.Where(t=>t.Enabled).ToArray();
                    if (feed != null) feed.UpdateMarkets(markets);
                    else if (markets.Length > 0 && price.Length > 0) feed = new(Host.api,markets,price);
                    else if (markets.Length > 0) status.Text = "Нет порогов";
                }
                Tick();
            }

            private void Fill()
            {
                var scroll = FindScroll(table);
                double offset = scroll?.VerticalOffset ?? 0;
                var key = (table.SelectedItem as Entry)?.Market.Key;
                var rows = markets.Select(m =>
                {
                    var s = snapshots.GetValueOrDefault(m.Key);
                    BookmarkColor? bookmark = Options.CoinBookmarks.TryGetValue(m.Key, out var color) && Enum.IsDefined(color)
                        ? color : null;
                    return new Entry(m,s?.Turnover,s?.Change, Bookmark: bookmark);
                }).Where(row => Options.CoinBookmarkFilter == null || row.Bookmark == Options.CoinBookmarkFilter).ToArray();
                table.ItemsSource = rows;
                Sort();
                if (key != null) table.SelectedItem = rows.FirstOrDefault(e => e.Market.Key == key);
                scroll?.ScrollToVerticalOffset(offset);
            }

            private static ScrollViewer? FindScroll(DependencyObject node)
            {
                if (node is ScrollViewer scroll) return scroll;
                for (int i=0; i<VisualTreeHelper.GetChildrenCount(node); i++)
                    if (FindScroll(VisualTreeHelper.GetChild(node,i)) is { } result) return result;
                return null;
            }

            private async Task Refresh(int version)
            {
                busy = true;
                var token = lifetime.Token;
                try
                {
                    var results = await Task.WhenAll(markets.GroupBy(m=>m.Source).Select(g=>Host.api.Snapshots(g.ToArray(),token)));
                    if (token.IsCancellationRequested || version != generation) return;
                    var updated = results.SelectMany(result => result).ToArray();
                    foreach (var (key, snapshot) in updated) snapshots[key] = snapshot;
                    if (Kind == TileKind.Coins && updated.Length != 0) Fill();
                    refresh = Environment.TickCount64+30000;
                }
                catch (Exception ex) when (token.IsCancellationRequested || ChartFeatures.ExpectedNetworkError(ex)) { }
                finally { busy = false; }
            }

            public void Tick()
            {
                if (Chart != null)
                {
                    Chart.SetColibriEnabled(desk.Config.ColibriEnabled);
                    return;
                }
                if (depth != null)
                {
                    var levels = Levels = depth.Visible();
                    status.Text = $"{levels.Length} уровней";
                    board!.SetColibriEnabled(desk.Config.ColibriEnabled);
                    board.Update(levels,depth.Status(),depth.PendingCatalogs.Select(s=>(s,Host.catalogs.GetValueOrDefault(s)?.Error)).ToArray(),false);
                    return;
                }
                if (!busy && markets.Length > 0 && Environment.TickCount64 >= refresh) _ = Refresh(generation);
                if (feed == null) return;
                var scroll = FindScroll(table);
                bool follow = scroll == null || scroll.ScrollableHeight-scroll.VerticalOffset < .5;
                bool added = false;
                for (int i=0; i<150 && feed.TryRead(out var signal); i++)
                {
                    if (signal == null || !Options.AllowsMovement(signal.Market) || !Options.Sources.Contains(signal.Market.Source) || !cooldown.TryAccept(signal.Market, Options.Cooldown)) continue;
                    var row = new Entry(signal.Market,snapshots.GetValueOrDefault(signal.Market.Key)?.Turnover,signal.Value,
                        DateTimeOffset.FromUnixTimeMilliseconds(signal.Time).ToLocalTime().ToString("HH:mm"),
                        signal.Seconds % 3600 == 0 ? $"{signal.Seconds/3600}h" :
                        signal.Seconds % 60 == 0 ? $"{signal.Seconds/60}m" : $"{signal.Seconds}s");
                    history.Add(row);
                    while (history.Count > 1000) history.RemoveAt(0);
                    added = true;
                    Host.notifications.PublishMovement(signal,Options,row.Money);
                }
                if (added && follow) table.ScrollIntoView(history[^1]);
            }

            public void Dispose()
            {
                lifetime.Cancel();
                feed?.Dispose();
                depth?.Dispose();
                Chart?.Activate(false);
                Chart?.Clear();
            }
        }
    }
}
