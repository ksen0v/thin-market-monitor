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
            string Window = "")
        {
            public string Ticker => Market.Ticker;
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
            private SpreadFilterMonitor? spreads;
            private VolumeFilterMonitor? amounts;
            private Market[] filterMarkets = [];
            private VolumeRule[] rules = [];
            private Market[] markets = [];
            private Dictionary<string, MarketSnapshot> snapshots = [];
            private long refresh;
            private bool busy;
            private int generation;

            public Tile(Studio owner, TileOptions options)
            {
                desk = owner;
                Options = options;
                var body = new DockPanel();
                var header = new DockPanel { Background = Terminal.Brush("Surface"), Height = 31 };
                DockPanel.SetDock(header, Dock.Top);
                body.Children.Add(header);
                var close = Button("×", () => desk.Close(this), "Закрыть панель");
                var edit = Button("⚙", Edit, "Настройки панели");
                foreach (var b in new[] { close, edit }) { DockPanel.SetDock(b, Dock.Right); header.Children.Add(b); }
                var title = new Grid { Children = { new TextBlock { Text = "  ⠿  "+Title(Kind), VerticalAlignment = VerticalAlignment.Center,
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
                Root.Child = new Grid { Children = { body, corner } };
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
                        () => desk.Config.FrameButtons, features) { PlotHeight = double.NaN };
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
                table.CanUserSortColumns = Kind == TileKind.Coins;
                if (Kind == TileKind.Moves) Column("↗","Open",28,link:true);
                if (Kind == TileKind.Moves) Column("Время","Time",52);
                Column("Монета","Ticker",87, link:true);
                Column("Биржа","Venue",68);
                Column("24 ч $","Money",61,"Amount");
                Column(Kind == TileKind.Moves ? "Импульс" : "24 ч %","Percent",64,"Change");
                if (Kind == TileKind.Moves)
                {
                    Column("Период","Window",62);
                    table.FrozenColumnCount = 1;
                    if (!desk.histories.TryGetValue(options,out var saved)) desk.histories[options] = saved = [];
                    history = saved;
                    table.ItemsSource = history;
                    table.Loaded += (_,_) => { if (history.Count > 0) table.ScrollIntoView(history[^1]); };
                }

                if (Kind == TileKind.Coins)
                    table.Sorting += (_,e) =>
                    {
                        e.Handled = true;
                        Options.Descending = Options.Sort != e.Column.SortMemberPath || !Options.Descending;
                        Options.Sort = e.Column.SortMemberPath;
                        Sort();
                        Host.Save();
                    };
            }

            internal void CheckLayout()
            {
                if (Chart == null && board == null)
                {
                    table.ItemsSource = new[] { new Entry(new Market(Venue.Binance,"BTCUSDT","BTC","USDT"),1500000,2.1,"12:00:00","Δ 1м") };
                    Root.UpdateLayout();
                    if (Kind == TileKind.Coins && table.Columns[0].GetCellContent(table.Items[0]) is TextBlock ticker)
                        ticker.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice,0,MouseButton.Left) { RoutedEvent = MouseLeftButtonDownEvent });
                    if (table.ItemContainerGenerator.ContainerFromIndex(0) == null)
                        throw new InvalidOperationException("Workspace row was not displayed.");
                }
                Edit();
                desk.popup.Child.UpdateLayout();
            }

            private void Drag(Grid target, bool resize)
            {
                var thumb = new Thumb { Cursor = resize ? Cursors.SizeNWSE : Cursors.SizeAll, Opacity = 0 };
                target.Children.Add(thumb);
                thumb.DragDelta += (_, e) =>
                {
                    double w = desk.canvas.ActualWidth, h = desk.canvas.ActualHeight;
                    if (w*h == 0) return;
                    var r = Options.Bounds(w,h);
                    if (resize)
                    {
                        Options.W = Math.Clamp(r.Width+e.HorizontalChange, Math.Min(245,w-r.X), w-r.X)/w;
                        Options.H = Math.Clamp(r.Height+e.VerticalChange, Math.Min(150,h-r.Y), h-r.Y)/h;
                    }
                    else
                    {
                        Options.X = Math.Clamp(r.X+e.HorizontalChange,0,Math.Max(0,w-r.Width))/w;
                        Options.Y = Math.Clamp(r.Y+e.VerticalChange,0,Math.Max(0,h-r.Height))/h;
                    }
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
                if (field == "Open") binding = new Binding { Source = "↗" };
                if (field == "Percent") style.Setters.Add(new Setter(TextBlock.ForegroundProperty, new Binding("Tint")));
                if (link)
                {
                    style.Setters.Add(new Setter(TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromRgb(66,183,246))));
                    style.Setters.Add(new Setter(CursorProperty, Cursors.Hand));
                    style.Setters.Add(new Setter(ToolTipProperty, field == "Open" ? "Открыть в Colibri" : new Binding("Market.Label")));
                    style.Setters.Add(new EventSetter(MouseLeftButtonDownEvent, new MouseButtonEventHandler((sender,e) =>
                    {
                        if (((TextBlock)sender).DataContext is not Entry row) return;
                        if (field == "Open")
                        {
                            if (desk.Config.ColibriEnabled) Host.colibri.Open(row.Market);
                            else status.Text = "Включите Colibri";
                        }
                        else desk.Select(row.Market);
                    })));
                    if (field == "Ticker")
                    {
                        style.Setters.Add(new EventSetter(MouseEnterEvent, new MouseEventHandler((s,_) =>
                        {
                            if (Options.Hover && ((TextBlock)s).DataContext is Entry row) desk.Hover(row.Market);
                        })));
                        style.Setters.Add(new EventSetter(MouseLeaveEvent, new MouseEventHandler((_,_) => desk.Hover(null))));
                    }
                }
                table.Columns.Add(new DataGridTextColumn { Header = label, Binding = binding, SortMemberPath = sort ?? field,
                    ElementStyle = style, MinWidth = width, Width = new DataGridLength(width,DataGridLengthUnitType.Star) });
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
                    .Where(m => (Options.Quote.Length == 0 || m.Quote == Options.Quote) &&
                        (Kind != TileKind.Moves || m.Streaming && desk.Config.ShowsSignalMarket(m))).DistinctBy(m => m.Key).ToArray();
                generation++;
                refresh = 0;
                status.Text = markets.Length == 0 ? "Нет рынков" : $"{markets.Length} пар";
                if (Kind == TileKind.Coins) Fill();
                else
                {
                    var next = Options.Filters.Where(r => r.Enabled).ToArray();
                    if (!markets.SequenceEqual(filterMarkets) || !next.SequenceEqual(rules) ||
                        (spreads != null) != (Options.Spread.Enabled && markets.Length > 0))
                    {
                        filterMarkets = markets;
                        rules = next;
                        amounts?.Dispose();
                        spreads?.Dispose();
                        amounts = markets.Length > 0 && rules.Length > 0 ? new(Host.api,markets,rules) : null;
                        spreads = markets.Length > 0 && Options.Spread.Enabled ? new(Host.api,markets) : null;
                    }
                    var price = Options.Prices.Where(t=>t.Enabled).ToArray();
                    var volume = Options.Volumes.Where(t=>t.Enabled).ToArray();
                    if (feed != null) feed.UpdateMarkets(markets);
                    else if (markets.Length > 0 && price.Length+volume.Length > 0)
                        feed = new(Host.api, markets, price, volume, Eligible(), referenceSeconds: Options.Reference);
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
                    return new Entry(m,s?.Turnover,s?.Change);
                }).ToArray();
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
                    snapshots = results.SelectMany(d=>d).ToDictionary();
                    if (Kind == TileKind.Coins) Fill();
                    refresh = Environment.TickCount64+30000;
                }
                catch (Exception ex) when (token.IsCancellationRequested || ChartFeatures.ExpectedNetworkError(ex)) { }
                finally { busy = false; }
            }

            private Market[] Eligible()
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var allowed = amounts?.Evaluate(now).Markets ?? markets;
                return spreads?.Evaluate(allowed,Options.Spread,now).Markets ?? allowed;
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
                if (amounts != null || spreads != null)
                {
                    var eligible = Eligible();
                    feed.SetEligible(eligible);
                    status.Text = $"{eligible.Length} / {markets.Length}";
                }
                var scroll = FindScroll(table);
                bool follow = scroll == null || scroll.ScrollableHeight-scroll.VerticalOffset < .5;
                bool added = false;
                for (int i=0; i<150 && feed.TryRead(out var signal); i++)
                {
                    if (signal == null || !Options.Sources.Contains(signal.Market.Source) || !cooldown.TryAccept(signal.Market, Options.Cooldown)) continue;
                    var row = new Entry(signal.Market,snapshots.GetValueOrDefault(signal.Market.Key)?.Turnover,signal.Value,
                        DateTimeOffset.FromUnixTimeMilliseconds(signal.Time).ToLocalTime().ToString("HH:mm:ss"),
                        (signal.Module == SignalModule.Volume ? "V " : "Δ ")+WindowName(signal.Seconds));
                    history.Add(row);
                    while (history.Count > Options.Limit) history.RemoveAt(0);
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
                amounts?.Dispose();
                spreads?.Dispose();
                Chart?.Activate(false);
                Chart?.Clear();
            }
        }
    }
}
