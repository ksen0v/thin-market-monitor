using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ThinMarketMonitor;

internal enum TileKind { Coins, Moves, Chart, Depth }

internal sealed class Desk
{
    public bool Magnet { get; set; } = true;
    public string Name { get; set; } = "Пространство 1";
    public List<TileOptions> Tiles { get; set; } = [];
}

internal sealed class TileOptions
{
    public TileKind Kind { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; } = .4;
    public double H { get; set; } = .5;
    public double TickerWidth { get; set; }
    public MarketSource[] Sources { get; set; } = [new(Venue.Binance)];
    public string Quote { get; set; } = "";
    public string Sort { get; set; } = "Amount";
    public bool Descending { get; set; } = true;
    public Dictionary<string, BookmarkColor> CoinBookmarks { get; set; } = new(StringComparer.Ordinal);
    public BookmarkColor? CoinBookmarkFilter { get; set; }
    public bool HideStocksAndFunds { get; set; }
    internal bool AllowsMovement(Market market) => !HideStocksAndFunds ||
        (market.Kinds & (MarketKind.StockOrFund | MarketKind.Index)) == 0;
    public bool Hover { get; set; } = true;
    public int Frame { get; set; } = 60;
    public string? MarketKey { get; set; }
    public ChartIndicatorOptions Indicators { get; set; } = ChartIndicatorOptions.Default;
    public Threshold[] Prices { get; set; } = Settings.Defaults;
    public int Cooldown { get; set; }
    public bool Popup { get; set; }
    public bool Sound { get; set; } = true;
    public SignalTone PriceTone { get; set; } = SignalTone.Rise;
    public double Minimum { get; set; } = 10000;
    public double Distance { get; set; } = 5;
    public int Age { get; set; } = 15;

    internal static Rect DragBounds(Rect start, Vector delta, bool resize, double width, double height, Rect[] neighbors)
    {
        static double Snap(double raw, double size, double min, double max, IEnumerable<double> edges)
        {
            double best = Math.Clamp(raw,min,max);
            double distance = 10.01;
            foreach (double edge in edges)
                foreach (double target in new[] { edge, edge-size })
                {
                    if (target < min || target > max || Math.Abs(target-raw) >= distance) continue;
                    distance = Math.Abs(target-raw);
                    best = target;
                }
            return best;
        }

        var xs = neighbors.SelectMany(r => new[] { r.Left, r.Right });
        var ys = neighbors.SelectMany(r => new[] { r.Top, r.Bottom });
        if (resize)
        {
            double right = Snap(start.Right+delta.X,0,Math.Min(width,start.Left+245),width,xs);
            double bottom = Snap(start.Bottom+delta.Y,0,Math.Min(height,start.Top+150),height,ys);
            return new Rect(start.TopLeft,new Point(right,bottom));
        }
        return new Rect(Snap(start.X+delta.X,start.Width,0,Math.Max(0,width-start.Width),xs),
            Snap(start.Y+delta.Y,start.Height,0,Math.Max(0,height-start.Height),ys),start.Width,start.Height);
    }

    internal Rect Bounds(double w, double h)
    {
        double width = Math.Clamp(W*w, Math.Min(w, 245), w);
        double height = Math.Clamp(H*h, Math.Min(h, 150), h);
        return new(Math.Clamp(X*w, 0, w-width), Math.Clamp(Y*h, 0, h-height), width, height);
    }
}

public partial class MainWindow
{
    private Studio? studio;

    private void SwitchStudio()
    {
        if (settings.StudioMode == (studio != null)) return;
        bool enable = settings.StudioMode;
        if (enable && fullscreenCell != null) ExitFullscreen();
        Workspace.Visibility = BottomNavigation.Visibility = enable ? Visibility.Collapsed : Visibility.Visible;
        StudioHost.Visibility = enable ? Visibility.Visible : Visibility.Collapsed;
        studio?.Dispose();
        studio = enable ? new Studio(this) : null;
        if (enable)
        {
            foreach (var cell in cells.Append(overviewChart)) cell.Activate(false);
        }
        else { RebuildGrid(); RefreshOverview(); }
        ConfigureDensities();
        ApplyFilter(true);
    }

    private sealed partial class Studio : IDisposable
    {
        private readonly MainWindow host;
        private Settings Config => host.settings;
        private Desk Current => Config.Desks[Config.DeskIndex];
        private readonly Canvas canvas = new() { ClipToBounds = true };
        private readonly Dictionary<TileOptions,System.Collections.ObjectModel.ObservableCollection<Entry>> histories = [];
        private readonly List<Tile> tiles = [];
        private readonly Button selector = new() { MinWidth = 180, MaxWidth = 310 };
        private readonly Button magnet = Terminal.IconButton("snap", "Привязка к краям панелей");
        private readonly DispatcherTimer leave = new() { Interval = TimeSpan.FromMilliseconds(520) };
        private readonly TextBlock hint = Terminal.Copy("Нажмите ＋ вверху справа, чтобы добавить панель");
        private readonly Popup popup = new() { Placement = PlacementMode.MousePoint, StaysOpen = false };
        private readonly DispatcherTimer delay = new() { Interval = TimeSpan.FromMilliseconds(350) };
        private ChartCell? preview;
        private Market? hovered;
        private Market? selected;
        private int z;
        public IEnumerable<ChartCell> Charts => tiles.Select(t => t.Chart).OfType<ChartCell>();
        public bool Uses(MarketSource source) => tiles.Any(t => t.Options.Sources.Contains(source));

        private static Button Button(string label, Action click, string tip)
        {
            var b = new Button { Content = label, ToolTip = tip, MinWidth = 28, Padding = new Thickness(6,2,6,2) };
            b.Click += (_, _) => click();
            return b;
        }

        public Studio(MainWindow owner)
        {
            host = owner;
            host.Deactivated += HidePreview;
            Config.Desks ??= [];
            Config.Desks.RemoveAll(d => d?.Tiles == null);
            if (Config.Desks.Count == 0) Config.Desks.Add(new());
            var bar = new DockPanel { Background = Terminal.Brush("Surface"), LastChildFill = false };
            void Right(UIElement child) { DockPanel.SetDock(child, Dock.Right); bar.Children.Add(child); }
            var settings = Terminal.IconButton("settings-nav","Общие настройки");
            settings.Click += (_,_) => host.ShowSettings();
            Right(settings);
            var add = new Button { Content = "＋", FontSize = 17, ToolTip = "Добавить панель", Width = 38 };
            Terminal.AttachMenu(add, Enum.GetValues<TileKind>().Select(kind =>
            {
                var item = new MenuItem { Header = Title(kind) };
                item.Click += (_, _) => Add(kind);
                return item;
            }), 174);
            Right(add);
            Right(Button("⊞", () =>
            {
                Config.Desks.Add(new() { Name = $"Пространство {Config.Desks.Count+1}" });
                Load(Config.Desks.Count-1);
            }, "Новое пространство"));
            Right(selector);
            selector.Click += (_,_) => DeskList();
            magnet.Click += (_,_) => { Current.Magnet = !Current.Magnet; UpdateBar(); host.Save(); };
            Right(magnet);
            DockPanel.SetDock(bar, Dock.Top);
            host.StudioHost.Children.Add(bar);
            host.StudioHost.Children.Add(new Grid { Children = { canvas, hint } });
            hint.HorizontalAlignment = HorizontalAlignment.Center;
            hint.VerticalAlignment = VerticalAlignment.Center;
            leave.Tick += (_,_) =>
            {
                if (preview is { } chart && (chart.IsMouseOver || chart.IsInteracting || chart.IsMouseCaptureWithin)) return;
                ClosePreview();
            };
            canvas.SizeChanged += (_, _) => { foreach (var tile in tiles) tile.Layout(); };
            delay.Tick += (_, _) => Preview();
            Load(Math.Clamp(Config.DeskIndex, 0, Config.Desks.Count-1));
        }

        private void UpdateBar()
        {
            selector.Content = Current.Name + "   ▾";
            magnet.Foreground = Terminal.Brush(Current.Magnet ? "Rising" : "Muted");
            magnet.Background = Terminal.Brush(Current.Magnet ? "RequiredSurface" : "Surface");
            magnet.ToolTip = Current.Magnet ? "Отключить магнит" : "Включить магнит";
        }

        private void DeskList()
        {
            var list = new StackPanel();
            foreach (var item in Config.Desks)
            {
                var row = new DockPanel { Margin = new Thickness(0,2,0,2) };
                var remove = Terminal.IconButton("trash", "Удалить «" + item.Name + "»");
                var rename = Terminal.IconButton("rename", "Переименовать «" + item.Name + "»");
                foreach (var button in new[] { remove, rename })
                {
                    DockPanel.SetDock(button, Dock.Right);
                    row.Children.Add(button);
                }
                var pick = Button(item.Name, () =>
                {
                    popup.IsOpen = false;
                    if (item != Current) Load(Config.Desks.IndexOf(item));
                },item.Name);
                pick.HorizontalContentAlignment = HorizontalAlignment.Left;
                if (item == Current) pick.Foreground = Terminal.Brush("Rising");
                row.Children.Add(pick);
                rename.Click += (_,_) =>
                {
                    var name = new TextBox { Text = item.Name, MaxLength = 48 };
                    var edit = new StackPanel { Children = { Terminal.Heading("Переименовать"),name } };
                    void SaveName()
                    {
                        if (name.Text.Trim() is not { Length: >0 } value) return;
                        item.Name = value;
                        UpdateBar();
                        host.Save();
                        popup.IsOpen = false;
                    }
                    edit.Children.Add(Button("Сохранить",SaveName,"Сохранить название"));
                    name.KeyDown += (_,e) => { if (e.Key == System.Windows.Input.Key.Enter) SaveName(); };
                    Show(edit);
                    name.Focus();
                    name.SelectAll();
                };
                remove.Click += (_,_) =>
                {
                    popup.IsOpen = false;
                    if (MessageBox.Show(host, $"Удалить «{item.Name}» со всеми панелями?", "Рабочие пространства",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                    var current = Current;
                    foreach (var t in item.Tiles) histories.Remove(t);
                    Config.Desks.Remove(item);
                    if (Config.Desks.Count == 0) Config.Desks.Add(new());
                    if (item == current) Load(Math.Min(Config.DeskIndex, Config.Desks.Count-1));
                    else { Config.DeskIndex = Config.Desks.IndexOf(current); host.Save(); }
                };
                list.Children.Add(row);
            }
            Show(list);
        }

        private void Show(UIElement content)
        {
            popup.IsOpen = false;
            ClosePreview();
            popup.StaysOpen = false;
            popup.HorizontalOffset = popup.VerticalOffset = 0;
            popup.Child = new Border { Background = Terminal.Brush("Surface"), BorderBrush = Terminal.Brush("Outline"),
                BorderThickness = new Thickness(1), Padding = new Thickness(12), Width = 355,
                Child = new ScrollViewer { MaxHeight = Math.Min(580, host.ActualHeight*.85), Content = content,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
            popup.IsOpen = true;
        }

        private void Load(int index)
        {
            DisposeTiles();
            selected = null;
            Config.DeskIndex = index;
            UpdateBar();
            Current.Tiles.RemoveAll(t => t == null || !Enum.IsDefined(t.Kind) || t.Sources == null ||
                t.Sources.Any(s => !MarketSource.All.Contains(s)) || (t.Kind == TileKind.Moves && t.Quote == null) ||
                t.Prices == null);
            foreach (var tile in Current.Tiles) tile.Indicators = (tile.Indicators ?? ChartIndicatorOptions.Default).Normalized(keepContracts:false);
            foreach (var options in Current.Tiles) Mount(options);
            hint.Visibility = tiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            host.Save();
        }

        private static string Title(TileKind kind) => kind switch
        {
            TileKind.Coins => "Монеты", TileKind.Moves => "Движения", TileKind.Depth => "Плотности", _ => "График"
        };

        internal void Add(TileKind kind)
        {
            var o = new TileOptions { Kind = kind };
            (o.X,o.Y,o.W,o.H) = kind switch
            {
                TileKind.Coins => (0d,0d,.29,1d), TileKind.Moves => (.29,0d,.35,.53),
                TileKind.Chart => (.64,0d,.36,.53), _ => (.29,.53,.71,.47)
            };
            int copies = tiles.Count(t => t.Options.Kind == kind);
            if (copies > 0) { o.X = .05 * (copies % 9); o.Y = o.X; o.W = .45; o.H = .5; }
            var sources = kind switch
            {
                TileKind.Moves => MarketSource.All.Where(s => Config.Rule(s) == ListingRule.Require).ToArray(),
                TileKind.Depth => Config.Densities.EnabledSources(), _ => Config.EnabledOverviewSources()
            };
            if (sources.Length > 0) o.Sources = sources;
            if (kind == TileKind.Moves)
            {
                o.Prices = Config.Thresholds;
                o.Cooldown = Config.SignalCooldownMinutes;
                o.Popup = Config.SignalPopup;
            }
            Current.Tiles.Add(o);
            Mount(o,initial:true);
            host.Save();
        }

        private void Mount(TileOptions o, bool initial = false)
        {
            if (initial && canvas.ActualWidth <= 0) host.UpdateLayout();
            hint.Visibility = Visibility.Collapsed;
            var t = new Tile(this, o);
            tiles.Add(t);
            canvas.Children.Add(t.Root);
            t.Layout();
            t.Configure();
            if (initial && canvas.ActualWidth > 0)
            {
                double width = canvas.ActualWidth, height = canvas.ActualHeight;
                var bounds = o.Bounds(width,height);
                double desired = Math.Min(width,Math.Max(bounds.Width,t.InitialWidth()));
                var occupied = tiles.Where(other=>other != t).Select(other=>other.Options.Bounds(width,height))
                    .Where(r=>r.Top < bounds.Bottom-.5 && r.Bottom > bounds.Top+.5).OrderBy(r=>r.Left);
                double edge = 0;
                var gaps = new List<(double Left,double Width)>();
                foreach (var r in occupied)
                {
                    if (r.Left > edge) gaps.Add((edge,r.Left-edge));
                    edge = Math.Max(edge,r.Right);
                }
                if (edge < width) gaps.Add((edge,width-edge));
                var gap = gaps.Where(g=>g.Width >= desired || o.Kind == TileKind.Chart && g.Width >= 300)
                    .OrderBy(g=>Math.Abs(g.Left-bounds.Left)).FirstOrDefault();
                double left = Math.Min(bounds.Left,width-desired);
                if (gap.Width > 0)
                {
                    desired = Math.Min(desired,gap.Width);
                    left = Math.Clamp(left,gap.Left,Math.Max(gap.Left,gap.Left+gap.Width-desired));
                }
                o.X = left/width;
                o.W = desired/width;
                t.Layout();
            }
        }

        private void Close(Tile t)
        {
            t.Dispose();
            tiles.Remove(t);
            canvas.Children.Remove(t.Root);
            histories.Remove(t.Options);
            Current.Tiles.Remove(t.Options);
            if (tiles.Count == 0) hint.Visibility = Visibility.Visible;
            host.Save();
        }

        private void Select(Market m)
        {
            selected = m;
            foreach (var t in tiles.Where(t => t.Chart != null)) t.Assign(m);
            host.Save();
        }

        public void Key(KeyEventArgs e)
        {
            if (Keyboard.FocusedElement is TextBoxBase) return;
            var focused = Charts.FirstOrDefault(c => c.Plot.IsKeyboardFocused);
            var chart = Charts.FirstOrDefault(c => c.IsMouseOver) ??
                Charts.FirstOrDefault(c => c.IsKeyboardFocusWithin);
            if (e.Key == System.Windows.Input.Key.Delete && Keyboard.Modifiers == ModifierKeys.None &&
                (focused ?? chart)?.Plot.DeleteChartAnnotation() == true)
            {
                e.Handled = true;
                return;
            }
            if (chart == null) return;
            if (host.HandleDrawingShortcut(e, chart)) return;
            if (e.Key == Config.FrameUp || e.Key == Config.FrameDown)
                chart.CycleFrame(e.Key == Config.FrameUp ? 1 : -1);
            else if (e.Key == System.Windows.Input.Key.Escape) CancelAnnotation(chart.Plot);
            else return;
            e.Handled = true;
        }

        private void HidePreview(object? sender, EventArgs e) => ClosePreview();

        private void ClosePreview()
        {
            leave.Stop();
            delay.Stop();
            hovered = null;
            if (preview == null) return;
            preview.Activate(false);
            preview = null;
            popup.IsOpen = false;
            popup.Child = null;
        }

        private void Hover(Market? m)
        {
            delay.Stop();
            leave.Stop();
            hovered = m;
            if (m == null)
            {
                if (preview != null) leave.Start();
                return;
            }
            if (Charts.Any()) return;
            if (preview?.Instrument?.Key == m.Key) return;
            delay.Start();
        }

        private void Preview()
        {
            delay.Stop();
            if (hovered == null || Charts.Any() || !host.IsActive) return;
            if (preview != null)
            {
                if (!preview.IsMouseOver) preview.Assign(hovered,false);
                return;
            }
            if (popup.IsOpen) return;
            preview = new ChartCell(host.api, 0, null, () => {}, () => 0, () => Config.Ruler, () => Config.FrameButtons, compact:true)
                { Width = 440, Height = 260, PlotHeight = double.NaN };
            preview.MouseEnter += (_,_) => { leave.Stop(); delay.Stop(); };
            preview.MouseLeave += (_,_) => leave.Start();
            preview.Assign(hovered, false);
            preview.Activate(true);
            popup.StaysOpen = true;
            popup.Child = preview;
            popup.HorizontalOffset = 18;
            popup.VerticalOffset = 18;
            popup.IsOpen = true;
        }

        internal void CheckPanels()
        {
            var start = new Rect(0,0,300,200);
            Rect[] neighbor = [new(400,300,300,200)];
            var moved = TileOptions.DragBounds(start,new(94,103),false,900,700,neighbor);
            var resized = TileOptions.DragBounds(start,new(95,102),true,900,700,neighbor);
            if (moved.BottomRight != neighbor[0].TopLeft || resized.BottomRight != neighbor[0].TopLeft ||
                TileOptions.DragBounds(start,new(94,103),false,900,700,[]).X != 94)
                throw new InvalidOperationException("Panel snapping failed.");
            foreach (var chart in Charts) chart.Activate(false);
            foreach (var tile in tiles)
            {
                tile.CheckLayout();
                popup.IsOpen = false;
            }

        }

        public void CatalogChanged(MarketSource source)
        {
            foreach (var t in tiles)
                if (t.Chart != null || t.Options.Sources.Contains(source)) t.Configure();
        }

        public void Tick()
        {
            foreach (var tile in tiles) tile.Tick();
            var levels = tiles.SelectMany(t => t.Levels).ToLookup(l => l.Market.ListingAsset);
            foreach (var chart in Charts)
                if (chart.Instrument is { } m) chart.Plot.SetDensityLevels(DensityChartLevel.ForMarket(m,levels[m.ListingAsset]));
        }
        private void DisposeTiles()
        {
            ClosePreview();
            popup.IsOpen = false;
            popup.Child = null;
            foreach (var tile in tiles) tile.Dispose();
            tiles.Clear();
            canvas.Children.Clear();
        }
        public void Dispose() { host.Deactivated -= HidePreview; DisposeTiles(); host.StudioHost.Children.Clear(); }
    }
}
