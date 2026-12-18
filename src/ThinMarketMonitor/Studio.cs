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
    public MarketSource[] Sources { get; set; } = [new(Venue.Binance)];
    public string Quote { get; set; } = "";
    public string Sort { get; set; } = "Amount";
    public bool Descending { get; set; } = true;
    public bool Hover { get; set; } = true;
    public bool Follow { get; set; } = true;
    public int Frame { get; set; } = 60;
    public string? MarketKey { get; set; }
    public ChartIndicatorOptions Indicators { get; set; } = ChartIndicatorOptions.Default;
    public Threshold[] Prices { get; set; } = Settings.Defaults;
    public Threshold[] Volumes { get; set; } = [];
    public VolumeRule[] Filters { get; set; } = [];
    public SpreadRule Spread { get; set; } = new();
    public int Reference { get; set; } = 3600;
    public int Cooldown { get; set; }
    public int Limit { get; set; } = 1000;
    public bool Popup { get; set; }
    public bool Sound { get; set; } = true;
    public SignalTone PriceTone { get; set; } = SignalTone.Rise;
    public SignalTone VolumeTone { get; set; } = SignalTone.Pulse;
    public double Minimum { get; set; } = 10000;
    public double Distance { get; set; } = 5;
    public int Age { get; set; } = 15;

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
        private readonly ComboBox selector = new() { Width = 185, DisplayMemberPath = nameof(Desk.Name) };
        private readonly TextBlock hint = Terminal.Copy("Нажмите ＋ вверху справа, чтобы добавить панель");
        private readonly Popup popup = new() { Placement = PlacementMode.MousePoint, StaysOpen = false };
        private readonly DispatcherTimer delay = new() { Interval = TimeSpan.FromMilliseconds(350) };
        private ChartCell? preview;
        private Market? hovered;
        private Market? selected;
        private int z;
        private bool switching;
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
            Right(Button("⚙", () => host.ShowSettings(), "Общие настройки"));
            var add = new Button { Content = "＋", FontSize = 17, ToolTip = "Добавить панель", Width = 38 };
            Terminal.AttachMenu(add, Enum.GetValues<TileKind>().Select(kind =>
            {
                var item = new MenuItem { Header = Title(kind) };
                item.Click += (_, _) => Add(kind);
                return item;
            }), 174);
            Right(add);
            Right(Button("⋯", EditDesk, "Название и удаление пространства"));
            Right(Button("⊞", () =>
            {
                Config.Desks.Add(new() { Name = $"Пространство {Config.Desks.Count+1}" });
                Load(Config.Desks.Count-1);
            }, "Новое пространство"));
            Right(selector);
            bar.Children.Add(Button("Уровни", () => host.ShowSettings(openPriceAlerts:true), "Ценовые оповещения"));
            DockPanel.SetDock(bar, Dock.Top);
            host.StudioHost.Children.Add(bar);
            host.StudioHost.Children.Add(new Grid { Children = { canvas, hint } });
            hint.HorizontalAlignment = HorizontalAlignment.Center;
            hint.VerticalAlignment = VerticalAlignment.Center;
            selector.SelectionChanged += (_, _) => { if (!switching && selector.SelectedIndex >= 0) Load(selector.SelectedIndex); };
            canvas.SizeChanged += (_, _) => { foreach (var tile in tiles) tile.Layout(); };
            delay.Tick += (_, _) => Preview();
            Load(Math.Clamp(Config.DeskIndex, 0, Config.Desks.Count-1));
        }

        private void EditDesk()
        {
            var name = new TextBox { Text = Current.Name, MaxLength = 48 };
            var box = new StackPanel { Children = { Terminal.Heading("Рабочее пространство"), name } };
            box.Children.Add(Button("Сохранить", () =>
            {
                if (name.Text.Trim() is not { Length: >0 } value) return;
                Current.Name = value;
                selector.Items.Refresh();
                popup.IsOpen = false;
                host.Save();
            }, "Переименовать"));
            if (Config.Desks.Count > 1)
                box.Children.Add(Button("Удалить пространство…", () =>
                {
                    if (MessageBox.Show(host, $"Удалить «{Current.Name}» со всеми панелями?", "Рабочие пространства",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                    foreach (var t in Current.Tiles) histories.Remove(t);
                    Config.Desks.Remove(Current);
                    Load(0);
                }, "Удалить"));
            Show(box);
        }

        private void Show(UIElement content)
        {
            popup.IsOpen = false;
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
            switching = true;
            Config.DeskIndex = index;
            selector.ItemsSource = Config.Desks.ToArray();
            selector.SelectedIndex = index;
            switching = false;
            Current.Tiles.RemoveAll(t => t == null || !Enum.IsDefined(t.Kind) || t.Sources == null ||
                t.Sources.Any(s => !MarketSource.All.Contains(s)) || t.Quote == null || t.Filters == null || t.Spread == null ||
                t.Prices == null || t.Volumes == null || t.Limit is < 1 or > 10000);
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
                o.Prices = Config.PriceModule ? Config.Thresholds : [];
                o.Volumes = Config.VolumeModule ? Config.VolumeGrowthThresholds : [];
                o.Filters = Config.VolumeFilters;
                o.Spread = Config.SpreadFilter;
                o.Reference = Config.VolumeReferenceSeconds;
                o.Cooldown = Config.SignalCooldownMinutes;
                o.Popup = Config.SignalPopup;
            }
            Current.Tiles.Add(o);
            Mount(o);
            host.Save();
        }

        private void Mount(TileOptions o)
        {
            hint.Visibility = Visibility.Collapsed;
            var t = new Tile(this, o);
            tiles.Add(t);
            canvas.Children.Add(t.Root);
            t.Layout();
            t.Configure();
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
            foreach (var t in tiles.Where(t => t.Chart != null && t.Options.Follow)) t.Assign(m);
            host.Save();
        }

        public void Key(KeyEventArgs e)
        {
            var chart = Charts.FirstOrDefault(c => c.IsMouseOver);
            if (chart == null) return;
            if (e.Key == Config.FrameUp || e.Key == Config.FrameDown)
                chart.CycleFrame(e.Key == Config.FrameUp ? 1 : -1);
            else if (e.Key == System.Windows.Input.Key.Escape) CancelAnnotation(chart.Plot);
            else return;
            e.Handled = true;
        }

        private void HidePreview(object? sender, EventArgs e) => Hover(null);

        private void Hover(Market? m)
        {
            delay.Stop();
            if (preview != null) { preview.Activate(false); popup.IsOpen = false; preview = null; }
            hovered = m;
            if (m != null && !Charts.Any()) delay.Start();
        }

        private void Preview()
        {
            delay.Stop();
            if (hovered == null || Charts.Any() || popup.IsOpen || !host.IsActive) return;
            preview = new ChartCell(host.api, 0, null, () => {}, () => 0, () => Config.Ruler, () => Config.FrameButtons)
                { Width = 440, Height = 260, PlotHeight = double.NaN };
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
            foreach (var chart in Charts) chart.Activate(false);
            foreach (var tile in tiles)
            {
                tile.CheckLayout();
                popup.IsOpen = false;
            }
            if (Charts.Single().Instrument?.Key != new Market(Venue.Binance,"BTCUSDT","BTC","USDT").Key)
                throw new InvalidOperationException("Ticker did not select the exact market.");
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
            Hover(null);
            popup.IsOpen = false;
            popup.Child = null;
            foreach (var tile in tiles) tile.Dispose();
            tiles.Clear();
            canvas.Children.Clear();
        }
        public void Dispose() { host.Deactivated -= HidePreview; DisposeTiles(); host.StudioHost.Children.Clear(); }
    }
}
