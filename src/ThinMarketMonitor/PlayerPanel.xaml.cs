using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ThinMarketMonitor;

internal sealed partial class PlayerPanel : UserControl, IDisposable
{
    private sealed record Coin(string Key, string Label, Market[] Markets);
    private sealed record RecordingRow(PlayerLibraryEntry Entry, string Title, string Description);
    private sealed record GapRow(string Label, long? At);
    private sealed record TapeRow(string Time, string Market, string Price, string Size, Brush Tone, string Detail);
    private sealed record Rate(double Value)
    {
        public override string ToString() => $"{Value:0.##}×";
    }

    private readonly PlayerLibrary library;
    private readonly PlayerFeedRunner runFeed;
    private readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(85) };
    private readonly Stopwatch playClock = new();
    private readonly Dictionary<MarketSource, Catalog> availableCatalogs = [];
    private readonly HashSet<string> selection = new(StringComparer.Ordinal);
    private Coin[] coins = [];
    private PlayerLadder[] ladders = [];
    private TextBlock[] captureStatus = [];
    private PlayerTapeRow[] lastTape = [];
    private Coin? selectedCoin;
    private PlayerRecorder? recorder;
    private Task? finishing;
    private PlayerReplay? replay;
    private bool disposed, saving, playing, internalPosition, loadingAssets, seeking, opening;
    private long position, playOrigin, refreshCaptureAfter, libraryGeneration, openGeneration;
    private long? pendingSeek;
    private double rate = 1;

    public PlayerPanel(PlayerLibrary library, PlayerFeedRunner runFeed)
    {
        this.library = library;
        this.runFeed = runFeed;
        InitializeComponent();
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
        bool updated = false;
        foreach (var (market, catalog) in catalogs)
            if (catalog.Error == null && !ReferenceEquals(availableCatalogs.GetValueOrDefault(market), catalog))
            {
                availableCatalogs[market] = catalog;
                updated = true;
            }
        if (!updated) return;
        coins = availableCatalogs.Values.SelectMany(catalog => catalog.Markets)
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
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (AssetList != null) FilterAssets();
    }

    private void AssetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!loadingAssets) SelectCoin(AssetList.SelectedItem as Coin);
    }

    private void SelectCoin(Coin? coin)
    {
        if (ReferenceEquals(selectedCoin, coin)) { UpdateSelection(); return; }
        if (selectedCoin?.Key != coin?.Key) selection.Clear();
        selectedCoin = coin;
        MarketChoices.Children.Clear();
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
                option.Checked += (_, _) =>
                {
                    if (selection.Count >= PlayerRecorder.MaxMarkets) option.IsChecked = false;
                    else selection.Add(market.Key);
                    UpdateSelection();
                };
                option.Unchecked += (_, _) => { selection.Remove(market.Key); UpdateSelection(); };
                group.Children.Add(option);
            }
            MarketChoices.Children.Add(Card(group, 191));
        }
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        if (SelectedCount == null) return;
        SelectedCount.Text = $"Выбрано {selection.Count} / {PlayerRecorder.MaxMarkets}";
        SelectionHint.Text = selection.Count == 0 ? "Выберите рынки для записи" :
            selection.Count == PlayerRecorder.MaxMarkets ? "Достигнут лимит рынков на запись" : "Стакан и публичные сделки";
        StartRecordingButton.IsEnabled = recorder == null && selection.Count > 0;
    }

    private void ShowRecording(object sender, RoutedEventArgs e) => Show(recorder == null ? SetupPage : CapturePage);

    private void Show(FrameworkElement page)
    {
        if (page != PlaybackPage) CloseReplay();
        if (page != LibraryPage) ++openGeneration;
        SetupPage.Visibility = ReferenceEquals(page, SetupPage) ? Visibility.Visible : Visibility.Collapsed;
        CapturePage.Visibility = ReferenceEquals(page, CapturePage) ? Visibility.Visible : Visibility.Collapsed;
        LibraryPage.Visibility = ReferenceEquals(page, LibraryPage) ? Visibility.Visible : Visibility.Collapsed;
        PlaybackPage.Visibility = ReferenceEquals(page, PlaybackPage) ? Visibility.Visible : Visibility.Collapsed;
        bool librarySelected = page == LibraryPage || page == PlaybackPage;
        NewRecordingTab.Foreground = Terminal.Brush(librarySelected ? "Text" : "Accent");
        LibraryTab.Foreground = Terminal.Brush(librarySelected ? "Accent" : "Text");
        UpdateTimer();
    }

    private void StartRecording(object sender, RoutedEventArgs e)
    {
        if (recorder != null || selectedCoin is not { } coin) return;
        var sources = coin.Markets.Where(market => selection.Contains(market.Key)).Select(PlayerStreams.Describe)
            .OfType<PlayerMarket>().ToArray();
        if (sources.Length == 0) return;
        SetNotice(null);
        var active = recorder = new(library, coin.Label, sources, runFeed);
        saving = false;
        CaptureTitle.Text = $"{active.Info.Asset}  /  Идёт запись";
        CaptureMarkets.Children.Clear();
        var labels = new List<TextBlock>(sources.Length);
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
        RecordingChanged?.Invoke(false);
        UpdateSelection();
        if (entry?.Index.EndReason is { } reason) SetNotice(reason);
        if (CapturePage.Visibility == Visibility.Visible || LibraryPage.Visibility == Visibility.Visible)
            await ScanLibrary(entry?.Info.Id);
        UpdateTimer();
    }

    private void RefreshCapture(PlayerRecorder active)
    {
        CaptureStatus.Text = $"{ElapsedLabel(active.Elapsed)}    {active.Events:N0} событий    {FileSize(active.Bytes)}";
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
                $"{entry.Info.Asset}    {entry.Info.Started.ToLocalTime():dd.MM.yyyy HH:mm:ss}",
                $"{ElapsedLabel(entry.Index.Duration)}    {FileSize(entry.Bytes)}    " +
                string.Join(", ", entry.Info.Markets.Select(market => $"{market.Market.Venue.Label()} {market.Market.Source.Segment}")))).ToArray();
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
        if (OpenRecordingButton != null) OpenRecordingButton.IsEnabled = !opening && Recordings.SelectedItem is RecordingRow;
    }

    private async Task OpenSelected()
    {
        if (opening || Recordings.SelectedItem is not RecordingRow item) return;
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
        CloseReplay();
        replay = reader;
        SetNotice(entry.Index.EndReason);
        Ladders.Children.Clear();
        ladders = entry.Info.Markets.Select(source => new PlayerLadder(source, Pause)).ToArray();
        foreach (var ladder in ladders) Ladders.Children.Add(ladder);
        FitLadders();
        Tape.ItemsSource = null;
        lastTape = [];
        RecordingLabel.Text = $"{entry.Info.Asset}    {entry.Info.Started.ToLocalTime():dd.MM.yyyy HH:mm:ss}    " +
            $"{entry.Info.Markets.Length} рынков";
        internalPosition = true;
        Timeline.Maximum = entry.Index.Duration;
        Timeline.Value = 0;
        internalPosition = false;
        var choices = entry.Index.Gaps.Select(gap => new GapRow(
            $"{ElapsedLabel(gap.From)}  {entry.Info.Markets[gap.Market].Market.Source.Label}  {FeedLabel(gap.Feed)}  {gap.Reason}", gap.From));
        GapChoices.ItemsSource = new[] { new GapRow($"Разрывы и подключение ({entry.Index.Gaps.Length})", null) }.Concat(choices).ToArray();
        GapChoices.SelectedIndex = 0;
        GapChoices.IsEnabled = entry.Index.Gaps.Length != 0;
        GapStrip.Show(entry.Index, entry.Index.EndReason != null);
        position = 0;
        UpdatePosition(entry, 0);
        UpdatePlayButton();
        Show(PlaybackPage);
        await Seek(0);
    }

    private void TimelineChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (internalPosition || replay == null) return;
        Pause();
        _ = Seek((long)e.NewValue);
    }

    private void ResizeLadders(object sender, SizeChangedEventArgs e) => FitLadders();

    private void FitLadders()
    {
        if (ladders.Length == 0) return;
        var width = Math.Clamp(Math.Floor((LadderScroll.ActualWidth - 2) / ladders.Length) - 1, 237, 330);
        foreach (var ladder in ladders) ladder.Width = width;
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
                try { frame = await Task.Run(() => active.MoveTo(at)); }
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
                for (int i = 0; i < ladders.Length; i++) ladders[i].Show(frame.Books[i]);
                ShowTape(frame, active.Entry.Info);
                UpdatePosition(active.Entry, at);
            }
        }
        finally { seeking = false; }
    }

    private void ShowTape(PlayerFrame frame, PlayerRecordingInfo info)
    {
        TapeStatus.Text = frame.Books.All(book => book.TradeIssue != null) ? "Подключение ленты или разрыв" :
            frame.Books.Any(book => book.TradeIssue != null) ? "Есть разрыв ленты • время получения" : "Время получения";
        if (frame.Tape.SequenceEqual(lastTape)) return;
        lastTape = frame.Tape;
        Tape.ItemsSource = frame.Tape.Select(row => PresentPrint(row, info)).ToArray();
    }

    private static TapeRow PresentPrint(PlayerTapeRow row, PlayerRecordingInfo info)
    {
        var source = info.Markets[row.Market];
        var print = row.Print;
        var at = info.Started.AddTicks(row.At * 10).ToLocalTime();
        string side = print.Side switch { PlayerSide.Buy => "Покупка", PlayerSide.Sell => "Продажа", _ => "Сторона неизвестна" };
        var size = PlayerLadder.Number(print.Size);
        var price = PlayerLadder.Number(print.Price);
        string sourceTime = DateTimeOffset.FromUnixTimeMilliseconds(print.ExchangeTime / 1000)
            .AddTicks(print.ExchangeTime % 1000 * 10).ToLocalTime().ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture);
        string detail = $"{source.Market.Label}\n{side}  {size} {source.Quantity} по {price} {source.Market.Quote}\n" +
            $"Время биржи {sourceTime} / получено {at:HH:mm:ss.fff}\n{source.Prints}";
        if (print.Id != null) detail += $"\nID сделки {print.Id}";
        if (print.BidOrder != null) detail += $"\nID bid {print.BidOrder}";
        if (print.AskOrder != null) detail += $"\nID ask {print.AskOrder}";
        if (print.Liquidation) detail += "\nЛиквидация";
        if (print.Rpi) detail += "\nRPI";
        string code = VenueCode(source.Market.Venue);
        if (source.Market.Venue != Venue.Alpha) code += source.Market.Contract == null ? " S" : " F";
        return new(at.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture), code,
            price, size, Terminal.Brush(print.Side switch { PlayerSide.Buy => "Rising", PlayerSide.Sell => "Falling", _ => "Muted" }), detail);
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
        if (recorder is { } active && CapturePage.Visibility == Visibility.Visible && !saving &&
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
        if (!disposed && IsVisible && (playing || recorder != null && CapturePage.Visibility == Visibility.Visible)) timer.Start();
        else timer.Stop();
    }

    private void CloseReplay()
    {
        Pause();
        pendingSeek = null;
        if (replay is not { } old) return;
        replay = null;
        Ladders.Children.Clear();
        ladders = [];
        Tape.ItemsSource = null;
        lastTape = [];
        _ = Task.Run(old.Dispose);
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
    private static string FeedLabel(PlayerFeed feed) => feed switch { PlayerFeed.Book => "стакан", PlayerFeed.Trades => "сделки", _ => "заявки" };
    private static string VenueCode(Venue venue) => venue switch
    {
        Venue.Binance => "BN", Venue.Alpha => "ALPHA", Venue.Bybit => "BY", Venue.Okx => "OKX", Venue.Gate => "GATE",
        Venue.KuCoin => "KU", Venue.Bitget => "BG", Venue.Kraken => "KR", Venue.Hyperliquid => "HL", Venue.Lighter => "LT",
        _ => venue.Label()
    };
    private static bool FileError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        timer.Stop();
        recorder?.Stop();
        CloseReplay();
    }
}
