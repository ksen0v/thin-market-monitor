using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace ThinMarketMonitor;

internal sealed partial class PlayerPanel : UserControl, IDisposable
{
    private sealed record Coin(string Key, string Label, Market[] Markets);
    private sealed record RecordingRow(PlayerLibraryEntry Entry, string Title, string Description, RecordingSource[] Sources);
    private sealed record RecordingSource(MarketSource Source)
    {
        public string Code => Source.Segment == Segment.Spot ? "S" : "F";
        public string Label => $"{Source.Venue.Label()} · {(Source.Segment == Segment.Spot ? "Спот" : "Фьючерсы")}";
        public FrameworkElement Icon => Terminal.VenueLogo(Source.Venue, 13);
    }
    private sealed record GapRow(string Label, long? At);
    private sealed record Rate(double Value)
    {
        public override string ToString() => $"{Value:0.##}×";
    }

    private readonly PlayerLibrary library;
    private readonly PlayerFeedRunner runFeed;
    private readonly Settings settings;
    private readonly Action? saveSettings;
    private readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(85) };
    private readonly Stopwatch playClock = new();
    private readonly Dictionary<MarketSource, Catalog> availableCatalogs = [];
    private readonly HashSet<string> selection = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> recordingMinimums = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> selectedMinimumKeys = new(StringComparer.Ordinal);
    private readonly Queue<Action> queuedSimulation = new();
    private Coin[] coins = [];
    private PlayerLadder[] ladders = [];
    private readonly List<int> ladderOrder = [];
    private TextBlock[] captureStatus = [];
    private PlayerFrame? lastFrame;
    private ILookup<int, PlayerTapeRow>? lastTrades;
    private PlayerSimulation? simulation;
    private PlayerSimMark?[] simulationMarks = [];
    private MenuItem[] marketItems = [];
    private Coin? selectedCoin;
    private PlayerRecorder? recorder;
    private Task? finishing;
    private PlayerReplay? replay;
    private bool disposed, saving, playing, internalPosition, loadingAssets, seeking, opening;
    private bool changingLibrary;
    private long position, playOrigin, refreshCaptureAfter, libraryGeneration, openGeneration;
    private long? pendingSeek;
    private double rate = 1;

    public PlayerPanel(PlayerLibrary library, PlayerFeedRunner runFeed, Settings? settings = null, Action? saveSettings = null)
    {
        this.library = library;
        this.runFeed = runFeed;
        this.settings = settings ?? new();
        this.saveSettings = saveSettings;
        InitializeComponent();
        SizeChanged += (_, e) => Drawer.Width = Math.Min(690, e.NewSize.Width);
        DepthInput.Text = AmountLabel(this.settings.PlayerDepthPercent);
        Speed.ItemsSource = new[] { .25, .5, 1, 2, 4, 8, 16, 32 }.Select(speed => new Rate(speed)).ToArray();
        Speed.SelectedIndex = 2;
        timer.Tick += Tick;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) Pause();
            UpdateTimer();
        };
        Show(SetupPage);
        FilterAssets();
    }

    public event Action<bool>? RecordingChanged;
    public bool IsRecording => recorder != null;

    public void SetCatalogs(IReadOnlyDictionary<MarketSource, Catalog> catalogs)
    {
        bool updated = false, lookupChanged = false;
        foreach (var (market, catalog) in catalogs)
        {
            if (catalog.HasSnapshot)
            {
                if (!ReferenceEquals(availableCatalogs.GetValueOrDefault(market)?.Markets, catalog.Markets))
                {
                    availableCatalogs[market] = catalog;
                    updated = true;
                }
                lookupChanged |= bitMartUnavailable.Remove(market);
            }
            else if (market.Venue == Venue.BitMart && !availableCatalogs.ContainsKey(market))
                lookupChanged |= bitMartUnavailable.Add(market);
        }
        if (updated || lookupChanged) RebuildCoins();
        if (updated && replay is { } active)
            for (int i = 0; i < ladders.Length; i++)
                ladders[i].CatalogTick = PriceTick(active.Entry.Info.Markets[i].Market);
    }

    private void RebuildCoins()
    {
        coins = availableCatalogs.Values.SelectMany(catalog => catalog.Markets).Concat(bitMartLookup
            .Where(pair => bitMartUnavailable.Contains(pair.Key.Source)).SelectMany(pair => pair.Value.Markets))
            .GroupBy(market => market.ListingAsset, StringComparer.Ordinal)
            .Select(group => new Coin(group.Key, group.First().Base,
                group.OrderBy(m => m.Venue.Label()).ThenBy(m => m.Source.Segment).ThenBy(m => m.Ticker).ToArray()))
            .Where(coin => coin.Markets.Any(market => PlayerStreams.Describe(market) != null))
            .OrderBy(coin => coin.Label, StringComparer.OrdinalIgnoreCase).ThenBy(coin => coin.Key, StringComparer.Ordinal).ToArray();
        FilterAssets();
    }

    private void FilterAssets()
    {
        string query = Search.Text.Trim();
        var matches = query.Length == 0 ? coins : coins.Where(c =>
                c.Label.Contains(query, StringComparison.OrdinalIgnoreCase) || c.Key.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.Markets.Any(market => market.Symbol.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(c => c.Label.Equals(query, StringComparison.OrdinalIgnoreCase) ? 0
                : c.Label.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 1 : 2).ToArray();
        loadingAssets = true;
        AssetList.ItemsSource = matches;
        AssetList.SelectedItem = matches.FirstOrDefault(c => c.Key == selectedCoin?.Key) ??
            (query.Length > 0 ? matches.FirstOrDefault() : null);
        loadingAssets = false;
        AssetSummary.Text = coins.Length == 0 ? "Ожидание каталогов бирж" : matches.Length == 0 ? "Монеты не найдены" :
            $"Монет {matches.Length:N0}";
        SelectCoin(AssetList.SelectedItem as Coin);
        RefreshBitMartLookup();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (AssetList != null) FilterAssets();
    }

    private void AssetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loadingAssets) return;
        SelectCoin(AssetList.SelectedItem as Coin);
        RefreshBitMartLookup();
    }

    private void SelectCoin(Coin? coin)
    {
        if (ReferenceEquals(selectedCoin, coin)) { UpdateSelection(); return; }
        if (selectedCoin?.Key != coin?.Key) selection.Clear();
        selectedCoin = coin;
        MarketChoices.Children.Clear();
        selectedMinimumKeys.Clear();
        MarketEmpty.Text = coin == null ? "Выберите монету из списка" : "";
        if (coin == null) { UpdateSelection(); return; }
        selection.IntersectWith(coin.Markets.Select(market => market.Key));
        foreach (var venue in coin.Markets.GroupBy(market => market.Venue))
        {
            var group = new StackPanel();
            var title = new DockPanel { Margin = new(0, 0, 0, 6) };
            title.Children.Add(new Border { Child = Terminal.VenueLogo(venue.Key, 15), Margin = new(0, 0, 6, 0) });
            title.Children.Add(new TextBlock { Text = venue.Key.Label(), FontWeight = FontWeights.SemiBold });
            group.Children.Add(title);
            foreach (var market in venue)
            {
                var support = PlayerStreams.Describe(market);
                var label = new TextBlock { Text = $"{market.Source.Segment}  {market.Ticker}", TextTrimming = TextTrimming.CharacterEllipsis };
                var option = new CheckBox { Content = label, Margin = new(0, 2, 0, 2), IsChecked = selection.Contains(market.Key),
                    IsEnabled = support != null, ToolTip = support == null ? "Публичный поток для записи не подключён" :
                        $"{market.Label}\n{support.Detail}\n{support.Prints}" };
                AutomationProperties.SetName(option, market.Label);
                ToolTipService.SetShowOnDisabled(option, true);
                group.Children.Add(option);
                if (support != null)
                {
                    var volume = new PlayerVolume(support);
                    string preference = volume.RecordingPreference;
                    selectedMinimumKeys[market.Key] = preference;
                    var minimum = new TextBox { Width = 62, FontSize = 10, MinHeight = 24, Margin = new(6, 0, 0, 0),
                        Text = RecordingMinimumText(preference),
                        IsEnabled = option.IsChecked == true,
                        ToolTip = "Минимальный объём одной сделки в записи. 0 — сохранять все сделки." };
                    AutomationProperties.SetName(minimum, $"Минимум сделки при записи {market.Label}");
                    var row = new DockPanel { Margin = new(17, 0, 0, 5) };
                    DockPanel.SetDock(minimum, Dock.Right);
                    row.Children.Add(minimum);
                    row.Children.Add(new TextBlock { Text = $"Мин. принт, {volume.FilterUnit}", FontSize = 10,
                        Foreground = Terminal.Brush("Muted"), VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis });
                    group.Children.Add(row);
                    minimum.TextChanged += (_, _) => { recordingMinimums[preference] = minimum.Text; UpdateSelection(); };
                    option.Checked += (_, _) => { selection.Add(market.Key); minimum.IsEnabled = true; UpdateSelection(); };
                    option.Unchecked += (_, _) => { selection.Remove(market.Key); minimum.IsEnabled = false; UpdateSelection(); };
                }
            }
            MarketChoices.Children.Add(Card(group, 191));
        }
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        if (StartRecordingButton == null || DepthInput == null || SelectionHint == null) return;
        SelectedCount.Text = $"Выбрано {selection.Count}";
        string? error = !TryDepth(out _) ? "Введите глубину больше 0%." :
            selection.Any(key => !TryRecordingMinimum(key, out _)) ? "Введите минимальный объём сделки от нуля." : null;
        SelectionHint.Text = error ?? "";
        SelectionHint.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
        StartRecordingButton.IsEnabled = recorder == null && selection.Count > 0 && error == null;
    }

    internal static bool TryAmount(string input, out decimal value) => decimal.TryParse(
        input.Trim().Replace(" ", "").Replace("\u00a0", "").Replace("\u202f", "").Replace(',', '.'),
        NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);

    private bool TryDepth(out decimal value) => TryAmount(DepthInput.Text, out value) && value > 0;

    private bool TryRecordingMinimum(string key, out decimal value) =>
        TryAmount(RecordingMinimumText(selectedMinimumKeys.GetValueOrDefault(key) ?? key), out value);

    private string RecordingMinimumText(string key) => recordingMinimums.GetValueOrDefault(key) ??
        AmountLabel(Math.Max(0, settings.PlayerTradeMinimums.GetValueOrDefault(key)));

    private void DepthChanged(object sender, TextChangedEventArgs e) => UpdateSelection();

    private void DepthCommitted(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!TryDepth(out decimal depth) || settings.PlayerDepthPercent == depth) return;
        settings.PlayerDepthPercent = depth;
        saveSettings?.Invoke();
    }

    private void ShowRecording(object sender, RoutedEventArgs e) => Show(recorder == null ? SetupPage : CapturePage);

    private async void OpenDrawerClick(object sender, RoutedEventArgs e)
    {
        if (LibraryPage.Visibility == Visibility.Visible) await ScanLibrary();
        else Show(recorder == null ? SetupPage : CapturePage);
    }

    private void CloseDrawerClick(object sender, RoutedEventArgs e) => CloseDrawer();

    private void DrawerKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || Drawer.Visibility != Visibility.Visible) return;
        CloseDrawer();
        e.Handled = true;
    }

    private void CloseDrawer()
    {
        ++openGeneration;
        ++libraryGeneration;
        Drawer.Visibility = Visibility.Collapsed;
        OpenDrawerButton.Visibility = Visibility.Visible;
        UpdateTimer();
    }

    private void Show(FrameworkElement page)
    {
        if (page == PlaybackPage)
        {
            PlaybackPage.Visibility = Visibility.Visible;
            CloseDrawer();
            return;
        }
        if (page != LibraryPage) ++openGeneration;
        SetupPage.Visibility = ReferenceEquals(page, SetupPage) ? Visibility.Visible : Visibility.Collapsed;
        CapturePage.Visibility = ReferenceEquals(page, CapturePage) ? Visibility.Visible : Visibility.Collapsed;
        LibraryPage.Visibility = ReferenceEquals(page, LibraryPage) ? Visibility.Visible : Visibility.Collapsed;
        bool librarySelected = page == LibraryPage;
        NewRecordingTab.Foreground = Terminal.Brush(librarySelected ? "Text" : "Accent");
        LibraryTab.Foreground = Terminal.Brush(librarySelected ? "Accent" : "Text");
        if (Drawer.Visibility != Visibility.Visible)
        {
            Drawer.Visibility = Visibility.Visible;
            OpenDrawerButton.Visibility = Visibility.Collapsed;
            DrawerSlide.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(Drawer.Width, 0, TimeSpan.FromMilliseconds(150)));
        }
        UpdateTimer();
    }

    private void StartRecording(object sender, RoutedEventArgs e)
    {
        if (recorder != null || selectedCoin is not { } coin || !TryDepth(out decimal depth)) return;
        var sources = new List<PlayerMarket>();
        foreach (var market in coin.Markets.Where(market => selection.Contains(market.Key)))
        {
            if (PlayerStreams.Describe(market) is not { } source || !TryRecordingMinimum(market.Key, out decimal minimum)) return;
            sources.Add(source with { TradeMinimum = minimum });
        }
        if (sources.Count == 0) return;
        SetNotice(null);
        settings.PlayerDepthPercent = depth;
        foreach (var source in sources)
        {
            string key = new PlayerVolume(source).RecordingPreference;
            if (source.TradeMinimum > 0) settings.PlayerTradeMinimums[key] = source.TradeMinimum;
            else settings.PlayerTradeMinimums.Remove(key);
        }
        saveSettings?.Invoke();
        var active = recorder = new(library, coin.Label, sources.ToArray(), runFeed, depth);
        saving = false;
        CaptureTitle.Text = $"{active.Info.Asset}  /  Идёт запись";
        CaptureMarkets.Children.Clear();
        var labels = new List<TextBlock>(sources.Count);
        foreach (var source in active.Info.Markets)
        {
            var group = new StackPanel();
            group.Children.Add(new TextBlock { Text = source.Market.Ticker, FontWeight = FontWeights.SemiBold });
            group.Children.Add(new TextBlock { Text = source.Market.Source.Label, Margin = new(0, 3, 0, 0),
                Foreground = Terminal.Brush("Muted") });
            var details = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Terminal.Brush("Muted"),
                FontSize = 11, Text = source.Detail, Margin = new(0, 4, 0, 6) };
            group.Children.Add(details);
            var label = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11 };
            group.Children.Add(label);
            CaptureMarkets.Children.Add(Card(group, 232));
            labels.Add(label);
        }
        captureStatus = labels.ToArray();
        StopRecordingButton.Visibility = Visibility.Visible;
        StopRecordingButton.IsEnabled = true;
        StopRecordingButton.Foreground = Terminal.Brush("Falling");
        OpenDrawerButton.Content = "● ☰";
        RecordingChanged?.Invoke(true);
        Show(CapturePage);
        RefreshCapture(active);
        finishing = Finish(active);
    }

    private async void StopRecordingClick(object sender, RoutedEventArgs e) => await StopRecording();

    public Task StopRecording()
    {
        if (recorder == null) return Task.CompletedTask;
        saving = true;
        StopRecordingButton.IsEnabled = false;
        CaptureTitle.Text = $"{recorder.Info.Asset}  /  Сохранение записи…";
        recorder.Stop();
        return finishing ?? Task.CompletedTask;
    }

    private async Task Finish(PlayerRecorder active)
    {
        PlayerLibraryEntry? entry = null;
        try { entry = await active.Completion; }
        catch (Exception ex) when (FileError(ex))
        {
            if (!disposed) SetNotice("Запись не сохранилась. " + ex.Message);
        }
        if (disposed) return;
        recorder = null;
        saving = false;
        StopRecordingButton.Visibility = Visibility.Collapsed;
        OpenDrawerButton.Content = "☰";
        RecordingChanged?.Invoke(false);
        UpdateSelection();
        if (entry?.Index.EndReason is { } reason) SetNotice(reason);
        if (Drawer.Visibility == Visibility.Visible && (CapturePage.Visibility == Visibility.Visible || LibraryPage.Visibility == Visibility.Visible))
            await ScanLibrary(entry?.Info.Id);
        UpdateTimer();
    }

    private void RefreshCapture(PlayerRecorder active)
    {
        CaptureStatus.Text = $"{ElapsedLabel(active.Elapsed)}    {active.Events:N0} событий    {FileSize(active.Bytes)}" +
            DepthSummary(active.Info);
        var values = active.Status;
        for (int i = 0; i < values.Count; i++)
        {
            var summary = values[i];
            string text = "Стакан  " + (summary.Book ?? "синхронизирован") + "\nСделки  " + (summary.Trades ?? "подключены");
            if (active.Info.Markets[i].OrderSnapshots) text += "\nЗаявки  " + (summary.Orders ?? "снимки доступны");
            captureStatus[i].Text = text;
            captureStatus[i].Foreground = Terminal.Brush(summary.Book == null && summary.Trades == null ? "Rising" : "Muted");
        }
    }

    private async void ShowLibrary(object sender, RoutedEventArgs e) => await ScanLibrary();

    private async Task ScanLibrary(Guid? select = null)
    {
        if (disposed) return;
        Show(LibraryPage);
        long generation = ++libraryGeneration;
        select ??= (Recordings.SelectedItem as RecordingRow)?.Entry.Info.Id;
        LibraryEmpty.Text = "Открываю библиотеку…";
        try
        {
            var (entries, unreadable) = await Task.Run(library.List);
            if (disposed || generation != libraryGeneration || LibraryPage.Visibility != Visibility.Visible) return;
            Recordings.ItemsSource = entries.Select(entry => new RecordingRow(entry,
                $"{(entry.Details.Pinned ? "◆ " : "")}{entry.Name}    {entry.Info.Started.ToLocalTime():dd.MM.yyyy HH:mm:ss}",
                $"{ElapsedLabel(entry.Index.Duration)}    {FileSize(entry.Bytes)}{DepthSummary(entry.Info)}",
                entry.Info.Markets.Select(market => market.Market.Source).Distinct()
                    .Select(source => new RecordingSource(source)).ToArray())).ToArray();
            if (select != null)
            {
                Recordings.SelectedItem = ((IEnumerable<RecordingRow>)Recordings.ItemsSource).FirstOrDefault(row => row.Entry.Info.Id == select);
                if (Recordings.SelectedItem is { } item) Recordings.ScrollIntoView(item);
            }
            LibraryEmpty.Text = entries.Length == 0 ? "Завершённые записи появятся здесь" : "";
            if (unreadable > 0) SetNotice($"Не удалось прочитать записей: {unreadable}");
        }
        catch (Exception ex) when (FileError(ex))
        {
            if (!disposed && generation == libraryGeneration) LibraryEmpty.Text = "Библиотека недоступна. " + ex.Message;
        }
        UpdateOpenButton();
    }

    private async void OpenSelected(object sender, RoutedEventArgs e) => await OpenSelected();
    private async void LibraryDoubleClick(object sender, MouseButtonEventArgs e) => await OpenSelected();
    private async void LibraryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await OpenSelected();
    }
    private void LibrarySelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateOpenButton();
    private void UpdateOpenButton()
    {
        bool enabled = !opening && !changingLibrary && Recordings.SelectedItem is RecordingRow;
        if (OpenRecordingButton != null) OpenRecordingButton.IsEnabled = enabled;
        if (LibraryActions != null) LibraryActions.IsEnabled = enabled;
    }

    private void ShowLibraryActions(object sender, RoutedEventArgs e)
    {
        if (Recordings.SelectedItem is not RecordingRow item || LibraryActions.ContextMenu is not { } menu) return;
        PinRecordingItem.Header = item.Entry.Details.Pinned ? "Открепить" : "Закрепить";
        menu.PlacementTarget = LibraryActions;
        menu.IsOpen = true;
    }

    private async void RenameRecording(object sender, RoutedEventArgs e)
    {
        if (Recordings.SelectedItem is not RecordingRow item) return;
        var input = new TextBox { Text = item.Entry.Name, Margin = new(0, 0, 0, 10), MaxLength = 100 };
        AutomationProperties.SetName(input, "Название записи");
        var dialog = new Window
        {
            Title = "Переименовать запись", Owner = Window.GetWindow(this), Width = 380, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var controls = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        controls.Children.Add(new Button { Content = "Отмена", IsCancel = true, Margin = new(0, 0, 6, 0) });
        var save = new Button { Content = "Сохранить", IsDefault = true, Style = Terminal.Style("PrimaryButton") };
        save.Click += (_, _) => dialog.DialogResult = true;
        controls.Children.Add(save);
        dialog.Content = new StackPanel { Margin = new(12), Children = { input, controls } };
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        if (dialog.ShowDialog() == true) await ChangeRecording(item.Entry, item.Entry.Details with { Name = input.Text });
    }

    private async void TogglePinRecording(object sender, RoutedEventArgs e)
    {
        if (Recordings.SelectedItem is RecordingRow item)
            await ChangeRecording(item.Entry, item.Entry.Details with { Pinned = !item.Entry.Details.Pinned });
    }

    private async void DeleteRecording(object sender, RoutedEventArgs e)
    {
        if (Recordings.SelectedItem is not RecordingRow item) return;
        string prompt = $"Удалить запись «{item.Entry.Name}»?";
        var answer = Window.GetWindow(this) is { } owner
            ? MessageBox.Show(owner, prompt, "Удаление записи", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(prompt, "Удаление записи", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes) await ChangeRecording(item.Entry, null);
    }

    private async Task ChangeRecording(PlayerLibraryEntry entry, PlayerRecordingDetails? details)
    {
        if (changingLibrary || opening) return;
        changingLibrary = true;
        UpdateOpenButton();
        try
        {
            if (details == null)
            {
                if (replay?.Entry.Info.Id == entry.Info.Id)
                {
                    PlaybackPage.Visibility = Visibility.Collapsed;
                    await CloseReplay();
                }
                await Task.Run(() => library.Delete(entry));
            }
            else
            {
                await Task.Run(() => library.SaveDetails(entry, details));
                if (!disposed && replay?.Entry.Info.Id == entry.Info.Id)
                    ShowRecordingLabel(entry with { Details = details with { Name = string.IsNullOrWhiteSpace(details.Name) ? null : details.Name.Trim() } });
            }
            if (!disposed && Drawer.Visibility == Visibility.Visible && LibraryPage.Visibility == Visibility.Visible)
                await ScanLibrary(details == null ? null : entry.Info.Id);
        }
        catch (Exception ex) when (FileError(ex))
        {
            if (!disposed) SetNotice("Не удалось изменить запись. " + ex.Message);
        }
        finally
        {
            changingLibrary = false;
            if (!disposed) UpdateOpenButton();
        }
    }

    private async Task OpenSelected()
    {
        if (opening || changingLibrary || Recordings.SelectedItem is not RecordingRow item) return;
        long generation = ++openGeneration;
        opening = true;
        UpdateOpenButton();
        try
        {
            await Open(item.Entry, generation);
        }
        catch (Exception ex) when (FileError(ex))
        {
            if (!disposed && generation == openGeneration) SetNotice("Запись не открылась. " + ex.Message);
        }
        finally
        {
            opening = false;
            if (!disposed) UpdateOpenButton();
        }
    }

    internal async Task Open(PlayerLibraryEntry entry, long? generation = null)
    {
        var reader = await Task.Run(() => new PlayerReplay(entry.Path));
        if (disposed || generation.HasValue && generation != openGeneration) { reader.Dispose(); return; }
        _ = CloseReplay();
        replay = reader;
        simulation = new(entry.Info.Markets);
        simulationMarks = new PlayerSimMark?[entry.Info.Markets.Length];
        SetNotice(entry.Index.EndReason);
        var tapeGaps = entry.Index.Gaps.Where(gap => gap.Feed == PlayerFeed.Trades).ToLookup(gap => gap.Market);
        ladders = entry.Info.Markets.Select((source, i) => new PlayerLadder(source, PriceTick(source.Market),
            settings.PlayerPreferences.Get(source.Market), tapeGaps[i].ToArray(),
            (field, next, scope) => SetLadderPreference(source.Market, field, next, scope),
            Pause, () => SetLadderVisible(i, false), (action, price, amount) => Simulate(i, action, price, amount),
            id => CancelSimulated(i, id), () => CloseSimulatedPosition(i), MoveLadder)).ToArray();
        ladderOrder.AddRange(Enumerable.Range(0, ladders.Length));
        marketItems = entry.Info.Markets.Select((source, i) =>
        {
            var item = new MenuItem { Header = source.Market.Label, IsCheckable = true, IsChecked = true, StaysOpenOnClick = true };
            item.Click += (_, _) => SetLadderVisible(i, item.IsChecked);
            return item;
        }).ToArray();
        LadderChoices.ContextMenu = new ContextMenu { ItemsSource = marketItems, Placement = PlacementMode.Bottom,
            PlacementTarget = LadderChoices, MaxHeight = 450 };
        ArrangeLadders();
        ShowRecordingLabel(entry);
        internalPosition = true;
        Timeline.Maximum = entry.Index.Duration;
        Timeline.Value = 0;
        internalPosition = false;
        var choices = entry.Index.Gaps.Select(gap => new GapRow(
            $"{ElapsedLabel(gap.From)}  {entry.Info.Markets[gap.Market].Market.Source.Label}  {FeedLabel(gap.Feed)}  {gap.Reason}", gap.From));
        GapChoices.ItemsSource = new[] { new GapRow($"Разрывы ({entry.Index.Gaps.Length})", null) }.Concat(choices).ToArray();
        GapChoices.SelectedIndex = 0;
        GapChoices.Visibility = entry.Index.Gaps.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        GapStrip.Visibility = entry.Index.Gaps.Length > 0 || entry.Index.EndReason != null ? Visibility.Visible : Visibility.Collapsed;
        GapStrip.Show(entry.Index, entry.Index.EndReason != null);
        position = 0;
        UpdatePosition(entry, 0);
        UpdatePlayButton();
        Show(PlaybackPage);
        await Seek(0);
    }

    private void ShowRecordingLabel(PlayerLibraryEntry entry) =>
        RecordingLabel.Text = $"{entry.Name}    {entry.Info.Started.ToLocalTime():dd.MM.yyyy HH:mm:ss}    " +
            $"{entry.Info.Markets.Length} рынков{DepthSummary(entry.Info)}";

    private void TimelineChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (internalPosition || replay == null) return;
        Pause();
        _ = Seek((long)e.NewValue);
    }

    private decimal? PriceTick(Market market) => market.PriceTick ??
        availableCatalogs.GetValueOrDefault(market.Source)?.Markets.FirstOrDefault(candidate => candidate.Key == market.Key)?.PriceTick;

    public void RefreshPreferences() => RefreshPreferences(null);

    private void RefreshPreferences(Func<Market, PlayerSetting?>? edited)
    {
        if (!DepthInput.IsKeyboardFocusWithin) DepthInput.Text = AmountLabel(settings.PlayerDepthPercent);
        if (replay is not { } active) return;
        for (int i = 0; i < ladders.Length; i++)
        {
            var market = active.Entry.Info.Markets[i].Market;
            ladders[i].RefreshPreferences(settings.PlayerPreferences.Get(market), edited?.Invoke(market));
        }
    }

    private void SetLadderPreference(Market market, PlayerSetting field, PlayerLadderSettings next, PlayerSettingScope scope)
    {
        settings.PlayerPreferences.Set(market, field, next, scope);
        RefreshPreferences(candidate => scope switch
        {
            PlayerSettingScope.All => field,
            PlayerSettingScope.Source when candidate.Source == market.Source => field,
            PlayerSettingScope.Instrument when candidate.Key == market.Key => field,
            _ => null
        });
        saveSettings?.Invoke();
    }

    private void ArrangeLadders(bool preserveWidths = false)
    {
        var widths = preserveWidths ? Ladders.Children.OfType<PlayerLadder>().ToDictionary(ladder => ladder,
            ladder => Ladders.ColumnDefinitions[Grid.GetColumn(ladder)].Width) : null;
        Ladders.Children.Clear();
        Ladders.ColumnDefinitions.Clear();
        var visible = ladderOrder.Where(i => ladders[i].Visibility == Visibility.Visible).ToArray();
        LaddersEmpty.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        LadderChoices.Content = $"Стаканы {visible.Length}/{ladders.Length} ▾";
        for (int i = 0; i < visible.Length; i++)
        {
            if (i > 0)
            {
                var separator = new GridSplitter
                {
                    Background = Terminal.Brush("Outline"), HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch, ResizeDirection = GridResizeDirection.Columns,
                    ResizeBehavior = GridResizeBehavior.PreviousAndNext, Cursor = Cursors.SizeWE,
                    ToolTip = "Изменить ширину соседних стаканов"
                };
                Add(separator, new GridLength(3));
            }
            var ladder = ladders[visible[i]];
            Add(ladder, widths?.GetValueOrDefault(ladder) ?? new GridLength(1, GridUnitType.Star));
        }

        void Add(UIElement element, GridLength width)
        {
            Grid.SetColumn(element, Ladders.ColumnDefinitions.Count);
            Ladders.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            Ladders.Children.Add(element);
        }
    }

    internal void MoveLadder(PlayerLadder from, PlayerLadder to, bool after)
    {
        int source = Array.IndexOf(ladders, from), target = Array.IndexOf(ladders, to);
        if (source < 0 || target < 0 || source == target || !ladderOrder.Remove(source)) return;
        ladderOrder.Insert(ladderOrder.IndexOf(target) + (after ? 1 : 0), source);
        ArrangeLadders(preserveWidths: true);
    }

    private void ChooseLadders(object sender, RoutedEventArgs e)
    {
        if (LadderChoices.ContextMenu is { } menu) menu.IsOpen = true;
    }

    private void SetLadderVisible(int index, bool visible)
    {
        var ladder = ladders[index];
        if (visible && ladder.Visibility != Visibility.Visible) ladder.ResetOpeningCompression();
        ladder.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        marketItems[index].IsChecked = visible;
        ArrangeLadders();
        if (!visible || lastFrame == null) return;
        ladder.Show(lastFrame.Books[index], lastTrades![index], position, simulationMarks[index]);
    }

    private void Simulate(int index, PlayerSimAction action, decimal price, decimal amount)
    {
        if (simulation is not { } paper || lastFrame == null) return;
        long at = position;
        var book = lastFrame.Books[index];
        RunSimulation(() =>
        {
            if (paper != simulation) return;
            if (paper.Enter(index, at, action, price, amount, book)) ShowSimulation(index);
            else ladders[index].ShowSimulationMessage("На этой позиции нет доступного объёма.");
        });
    }

    private void CancelSimulated(int index, int id)
    {
        if (simulation is not { } paper) return;
        long at = position;
        RunSimulation(() =>
        {
            if (paper != simulation) return;
            paper.Cancel(index, at, id);
            ShowSimulation(index);
        });
    }

    private void CloseSimulatedPosition(int index)
    {
        if (simulation is not { } paper || lastFrame == null) return;
        long at = position;
        var book = lastFrame.Books[index];
        RunSimulation(() =>
        {
            if (paper == simulation && paper.ClosePosition(index, at, book)) ShowSimulation(index);
        });
    }

    private void RunSimulation(Action update)
    {
        if (seeking) queuedSimulation.Enqueue(update);
        else update();
    }

    private void ShowSimulation(int index)
    {
        simulationMarks[index] = simulation?.View(index, position, lastFrame?.Books[index]);
        ladders[index].ShowSimulation(simulationMarks[index]);
    }

    private void GapChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GapChoices.SelectedItem is not GapRow { At: { } target }) return;
        Pause();
        GapChoices.SelectedIndex = 0;
        _ = Seek(target);
    }

    private async Task Seek(long target)
    {
        pendingSeek = target;
        if (seeking) return;
        seeking = true;
        try
        {
            while (!disposed && replay is { } active && pendingSeek is { } at)
            {
                pendingSeek = null;
                PlayerFrame frame;
                var paper = simulation;
                long? after = paper?.ScanFrom(at);
                try
                {
                    frame = await Task.Run(() =>
                    {
                        var result = active.MoveTo(at);
                        if (after.HasValue) paper!.Advance(at, active.PrintsBetween(after.Value, at));
                        return result;
                    });
                }
                catch (Exception ex) when (FileError(ex) || ex is ObjectDisposedException)
                {
                    if (disposed || active != replay) continue;
                    Pause();
                    SetNotice("Не удалось прочитать выбранный фрагмент. " + ex.Message);
                    pendingSeek = null;
                    break;
                }
                if (disposed || active != replay || !playing && pendingSeek != null) continue;
                position = at;
                lastFrame = frame;
                lastTrades = frame.Tape.ToLookup(row => row.Market);
                for (int i = 0; i < ladders.Length; i++)
                {
                    simulationMarks[i] = paper?.View(i, at, frame.Books[i]);
                    if (ladders[i].Visibility == Visibility.Visible)
                        ladders[i].Show(frame.Books[i], lastTrades[i], at, simulationMarks[i]);
                }
                UpdatePosition(active.Entry, at);
            }
        }
        finally
        {
            seeking = false;
            bool updated = queuedSimulation.Count != 0;
            while (queuedSimulation.TryDequeue(out var update)) update();
            if (updated && !disposed && simulation?.ScanFrom(position) != null) _ = Seek(position);
        }
    }

    private void UpdatePosition(PlayerLibraryEntry entry, long at)
    {
        internalPosition = true;
        Timeline.Value = at;
        internalPosition = false;
        Position.Text = $"{ElapsedLabel(at)} / {ElapsedLabel(entry.Index.Duration)}";
        Position.ToolTip = entry.Info.Started.AddTicks(at * 10).ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss.fff");
    }

    private void TogglePlay(object sender, RoutedEventArgs e)
    {
        if (playing) { Pause(); return; }
        if (replay is not { } active || active.Entry.Index.Duration == 0) return;
        playOrigin = position >= active.Entry.Index.Duration ? 0 : position;
        playClock.Restart();
        playing = true;
        _ = Seek(playOrigin);
        UpdatePlayButton();
        UpdateTimer();
    }

    private void SpeedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Speed.SelectedItem is not Rate speed) return;
        if (playing)
        {
            playOrigin = PlayTime();
            playClock.Restart();
        }
        rate = speed.Value;
    }

    private long PlayTime() => playOrigin + (long)(playClock.Elapsed.Ticks / 10 * rate);

    private void Pause()
    {
        if (!playing) return;
        playing = false;
        playClock.Stop();
        pendingSeek = null;
        UpdatePlayButton();
        UpdateTimer();
    }

    private void Tick(object? sender, EventArgs e)
    {
        if (recorder is { } active && Drawer.Visibility == Visibility.Visible && CapturePage.Visibility == Visibility.Visible && !saving &&
            Environment.TickCount64 >= refreshCaptureAfter)
        {
            refreshCaptureAfter = Environment.TickCount64 + 300;
            RefreshCapture(active);
        }
        if (!playing || replay is not { } current || seeking) return;
        long end = current.Entry.Index.Duration;
        long target = Math.Min(PlayTime(), end);
        if (target >= end) Pause();
        _ = Seek(target);
    }

    private void UpdatePlayButton()
    {
        string label = playing ? "Пауза" : "Играть";
        PlayButton.Content = Terminal.LabelWithIcon(playing ? "pause" : "play", label, 6);
        AutomationProperties.SetName(PlayButton, label);
        PlayButton.IsEnabled = replay?.Entry.Index.Duration > 0;
    }

    private void UpdateTimer()
    {
        if (!disposed && IsVisible && (playing || recorder != null && Drawer.Visibility == Visibility.Visible &&
            CapturePage.Visibility == Visibility.Visible)) timer.Start();
        else timer.Stop();
    }

    private Task CloseReplay()
    {
        Pause();
        pendingSeek = null;
        if (replay is not { } old) return Task.CompletedTask;
        replay = null;
        simulation = null;
        queuedSimulation.Clear();
        simulationMarks = [];
        marketItems = [];
        lastFrame = null;
        lastTrades = null;
        if (LadderChoices.ContextMenu is { } menu) menu.IsOpen = false;
        LadderChoices.ContextMenu = null;
        Ladders.Children.Clear();
        Ladders.ColumnDefinitions.Clear();
        ladderOrder.Clear();
        ladders = [];
        return Task.Run(old.Dispose);
    }

    private void SetNotice(string? text)
    {
        Notice.Text = text ?? "";
        Notice.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static Border Card(UIElement content, double width) => new()
    {
        Child = content, Width = width, Margin = new(4), Padding = new(9), Background = Terminal.Brush("Surface"),
        BorderBrush = Terminal.Brush("Outline"), BorderThickness = new(1), VerticalAlignment = VerticalAlignment.Top
    };

    internal static string ElapsedLabel(long microseconds)
    {
        var time = TimeSpan.FromTicks(microseconds * 10);
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds / 100}" :
            $"{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds / 100}";
    }

    private static string FileSize(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / (1024d * 1024):0.0} МБ" : $"{bytes / 1024d:0.0} КБ";
    internal static string AmountLabel(decimal amount) => amount.ToString("0.############################", CultureInfo.CurrentCulture);
    private static string DepthSummary(PlayerRecordingInfo info) => info.DepthPercent is { } depth
        ? $"    Глубина ±{AmountLabel(depth)}%" : "";
    private static string FeedLabel(PlayerFeed feed) => feed switch { PlayerFeed.Book => "стакан", PlayerFeed.Trades => "сделки", _ => "заявки" };
    private static bool FileError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        bitMartRequest?.Cancel();
        timer.Stop();
        recorder?.Stop();
        _ = CloseReplay();
    }
}
