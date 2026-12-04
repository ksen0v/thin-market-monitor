using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ThinMarketMonitor;

internal static class PlayerChecks
{
    public static async Task Run()
    {
        using var temp = Directory.CreateTempSubdirectory("tmm-player-").AsDisposable();
        var library = new PlayerLibrary(temp.Path);
        var spot = PlayerStreams.Describe(new(Venue.Binance, "BTCUSDT", "BTC", "USDT"))!;
        var lighter = PlayerStreams.Describe(new(Venue.Lighter, "1", "BTC", "USDC", new("perp")))!;
        var emitters = new[] { new TaskCompletionSource<Action<PlayerEvent>>(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource<Action<PlayerEvent>>(TaskCreationOptions.RunContinuationsAsynchronously) };
        var first = new PlayerRecorder(library, "BTC", [spot, lighter], async (market, emit, ct) =>
        {
            emitters[market == spot ? 0 : 1].SetResult(emit);
            await Task.Delay(Timeout.Infinite, ct);
        });
        var second = new PlayerRecorder(library, "ETH", [spot], (_, _, ct) => Task.Delay(Timeout.Infinite, ct));
        try
        {
            var emit = await Task.WhenAll(emitters.Select(t => t.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(3);
            emit[0](new(PlayerEventKind.TradeReady));
            emit[0](Book(PlayerEventKind.BookSnapshot, 1, [new(100m, 4m), new(95m, 8m)], [new(101m, 7m)]));
            emit[1](new(PlayerEventKind.TradeReady));
            emit[1](Book(PlayerEventKind.BookSnapshot, 1, [new(102m, 1.5m)], [new(103m, 2m)]));
            emit[1](new(PlayerEventKind.OrderSnapshot, Orders: [new("08444206897", BookSide.Bid, 102m, 1.25m)]));
            emit[0](new(PlayerEventKind.Prints, Prints: [new(100m, 0.002m, 1_798_000_000_000_000, PlayerSide.Sell, "a")]));
            await Task.Delay(3);
            var deep = Enumerable.Range(1, 84).Select(i => new PlayerLevel(90m + i / 100m, 1m)).ToArray();
            for (int i = 0; i < 1_120; i++)
                emit[0](Book(PlayerEventKind.BookDelta, i + 2, [new(100m, i + 5), new(95m, 0m), ..deep], []));
            await Task.Delay(3);
            emit[0](new(PlayerEventKind.BookGap, Note: "Проверка пропуска"));
            emit[0](new(PlayerEventKind.TradeGap, Note: "Проверка переподписки"));
            // A delta alone must never reactivate a book inside an outage.
            emit[0](Book(PlayerEventKind.BookDelta, 3_000, [new(1_000m, 9m)], []));
            emit[1](new(PlayerEventKind.Prints, Prints: [new(103, 1.123m, 1_797_000_000_000_000, PlayerSide.Buy, "b",
                BidOrder: "08444206897", AskOrder: "900001")]));
            await Task.Delay(3);
            emit[0](Book(PlayerEventKind.BookSnapshot, 3_500, [new(110m, 3m)], [new(111m, 9m)]));
            emit[0](new(PlayerEventKind.TradeReady));
            emit[0](Book(PlayerEventKind.BookDelta, 3_501, [new(110m, 0m), new(109m, 2m)], []));
            Check(library.List().Entries.Length == 0, "In-progress recordings must stay out of the library.");
            second.Stop();
            var other = await second.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            var digest = SHA256.HashData(File.ReadAllBytes(other.Path));
            Check(library.List().Entries.Length == 1, "Only the completed parallel recording should be visible.");
            first.Stop();
            var entry = await first.Completion.WaitAsync(TimeSpan.FromSeconds(8));
            Check(library.List().Entries.Length == 2 && digest.SequenceEqual(SHA256.HashData(File.ReadAllBytes(other.Path))),
                "Both recordings must open independently without changing the earlier file.");
            var events = ReadEvents(entry);
            Check(entry.Index.Chunks.Length >= 2 && events.Length == entry.Index.Events, "The journal must be partitioned and complete.");
            Check(events.Zip(events.Skip(1)).All(pair => pair.First.At <= pair.Second.At), "The journal must preserve reception order.");
            long firstPrint = events.First(row => row.Kind == PlayerEventKind.Prints).At;
            long hole = events.Single(row => row.Kind == PlayerEventKind.BookGap).At;
            long holePrint = events.Last(row => row.Kind == PlayerEventKind.Prints).At;
            long recovered = events.Last(row => row.Kind == PlayerEventKind.BookSnapshot).At;
            Check(entry.Index.Gaps.Any(gap => gap.From == hole && gap.To == recovered && gap.Feed == PlayerFeed.Book),
                "A reconnect must close the original gap at the new snapshot.");
            using var replay = new PlayerReplay(entry.Path);
            var end = replay.MoveTo(entry.Index.Duration);
            Check(end.Books[0].Bids.SequenceEqual(new[] { new PlayerLevel(109m, 2m) }) && end.Books[0].Asks[0].Price == 111,
                "The replacement snapshot and the deletion must be applied.");
            Check(end.Books[1].Orders?.Single().Id == "08444206897" && end.Tape[0].Print.BidOrder == "08444206897" &&
                end.Tape[0].Print.ExchangeTime < end.Tape[1].Print.ExchangeTime, "Order IDs and wire order of the trades must survive reload.");
            var inside = replay.MoveTo(holePrint);
            Check(inside.Books[0].BookIssue != null && inside.Books[0].Bids.Length == 0 && inside.Books[1].Bids[0].Price == 102,
                "Seeking into a gap stays blank only for the affected book.");
            var start = replay.MoveTo(firstPrint);
            Check(start.Books[0].Bids[1].Price == 95 && start.Tape.Length == 1 && start.Tape[0].Print.Id == "a",
                "Rewinding must restore the prior book and omit future trades.");
            Check(SameFrame(end, replay.MoveTo(entry.Index.Duration)), "Repeat playback must reconstruct the same markets and tape.");
            File.WriteAllBytes(Path.Combine(temp.Path, "incomplete" + PlayerLibrary.Extension), [0, 1, 2, 3, 4]);
            Check(library.List().Unreadable == 1, "A damaged file must not prevent a good recording from opening.");
            VerifyContinuity(spot);
        }
        finally
        {
            first.Stop();
            second.Stop();
            await Task.WhenAll(first.Completion, second.Completion);
        }
    }

    private static void VerifyContinuity(PlayerMarket spot)
    {
        bool rejected = false;
        try { PlayerStreams.ApplyRange(new(PlayerEventKind.BookDelta, Sequence: 14, FirstSequence: 13), 11); }
        catch (IOException) { rejected = true; }
        Check(rejected && !PlayerStreams.ApplyRange(new(PlayerEventKind.BookDelta, Sequence: 10, FirstSequence: 8), 11),
            "A missing update must be rejected and an obsolete one ignored.");
        Check(PlayerStreams.AcceptBinanceLinked(new(PlayerEventKind.BookDelta, Sequence: 300, FirstSequence: 210, PreviousSequence: 195),
            200, false, alpha: true), "Alpha must bridge using pu, even when U skips update IDs.");
        rejected = false;
        try { PlayerStreams.AcceptBybit(83, 990, 1, 21, linked: true); }
        catch (IOException) { rejected = true; }
        Check(rejected && !PlayerStreams.AcceptBybit(83, 990, 1, 21, linked: false),
            "A live Bybit reset needs a new seed, while an obsolete buffered update must be ignored.");
        var state = new PlayerBook(spot with { Depth = 2 });
        state.Apply(Book(PlayerEventKind.BookSnapshot, 1, [new(100m, 1m), new(98m, 1m)], []));
        state.Apply(Book(PlayerEventKind.BookDelta, 2, [new(97m, 7m), new(99m, 5m), new(100m, 0m)], []));
        Check(state.View().Bids.Select(level => level.Price).SequenceEqual(new[] { 99m, 98m }),
            "Updates outside limited snapshot coverage must not be presented as complete depth.");
    }

    public static async Task<int> Live(string directory, string? scope = null)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var api = new ExchangeApi(http);
        var streams = new PlayerStreams(api);
        var library = new PlayerLibrary(directory);
        var all = new Market[]
        {
            new(Venue.Binance, "BTCUSDT", "BTC", "USDT"),
            new(Venue.Binance, "BTCUSDT", "BTC", "USDT", new("usdm")),
            new(Venue.Binance, "BTCUSD_PERP", "BTC", "USD", new("coinm", 100, QuantityUnit.Quote)),
            new(Venue.Bybit, "BTCUSDT", "BTC", "USDT"),
            new(Venue.Bybit, "BTCUSDT", "BTC", "USDT", new("linear")),
            new(Venue.Bybit, "BTCUSD", "BTC", "USD", new("inverse", Unit: QuantityUnit.Quote)),
            new(Venue.Okx, "BTC-USDT", "BTC", "USDT"),
            new(Venue.Okx, "BTC-USDT-SWAP", "BTC", "USDT", new("SWAP")),
            new(Venue.Gate, "BTC_USDT", "BTC", "USDT"),
            new(Venue.Gate, "BTC_USDT", "BTC", "USDT", new("futures/usdt")),
            new(Venue.KuCoin, "BTC-USDT", "BTC", "USDT"),
            new(Venue.KuCoin, "XBTUSDTM", "BTC", "USDT", new("contract")),
            new(Venue.Bitget, "BTCUSDT", "BTC", "USDT"),
            new(Venue.Bitget, "BTCUSDT", "BTC", "USDT", new("USDT-FUTURES")),
            new(Venue.Kraken, "XBTUSD", "BTC", "USD", Identifiers: new(Stream: "BTC/USD")),
            new(Venue.Kraken, "PF_XBTUSD", "BTC", "USD", new("derivatives")),
            new(Venue.Hyperliquid, "BTC", "BTC", "USDC", new("perp")),
            new(Venue.Lighter, "1", "BTC", "USDC", new("perp")),
            new(Venue.Mexc, "BTCUSDT", "BTC", "USDT"),
            new(Venue.Mexc, "BTC_USDT", "BTC", "USDT", new("contract")),
            new(Venue.Weex, "BTCUSDT", "BTC", "USDT"),
            new(Venue.Weex, "BTCUSDT", "BTC", "USDT", new("linear")),
            new(Venue.Htx, "btcusdt", "BTC", "USDT"),
            new(Venue.Htx, "BTC-USDT", "BTC", "USDT", new("linear")),
            new(Venue.Htx, "BTC-USD", "BTC", "USD", new("inverse")),
            new(Venue.Alpha, "ALPHA_409USDT", "EVAA", "USDT"),
            new(Venue.Gate, "EVAA_USDT", "EVAA", "USDT"),
            new(Venue.Bitget, "EVAAUSDT", "EVAA", "USDT"),
            new(Venue.KuCoin, "EVAA-USDT", "EVAA", "USDT")
        };
        if (scope != null)
            all = all.Where(market => scope.Split(',').Contains(market.Venue.ToString(), StringComparer.OrdinalIgnoreCase)).ToArray();
        Check(all.Length > 0, "Select an exchange from the live player probes.");
        bool success = true;
        foreach (var group in all.GroupBy(market => market.Base).SelectMany(asset => asset.Chunk(PlayerRecorder.MaxMarkets)))
        {
            var recorder = new PlayerRecorder(library, group[0].Base, group.Select(market => PlayerStreams.Describe(market)!).ToArray(),
                streams.Record);
            try { await Task.Delay(TimeSpan.FromSeconds(18)); }
            finally { recorder.Stop(); }
            var entry = await recorder.Completion.WaitAsync(TimeSpan.FromSeconds(30));
            var events = ReadEvents(entry);
            using var replay = new PlayerReplay(entry.Path);
            foreach (long at in new[] { entry.Index.Duration / 2, entry.Index.Duration, 0, entry.Index.Duration / 3 })
            {
                var linear = new PlayerState(entry.Info.Markets);
                foreach (var item in events.TakeWhile(row => row.At <= at)) linear.Apply(item);
                Check(SameFrame(linear.Frame(), replay.MoveTo(at)), $"Indexed seek diverged at {at} in {entry.Info.Id}.");
            }
            Console.WriteLine($"{entry.Path}: {entry.Index.Events} events, {entry.Bytes:N0} bytes");
            for (int i = 0; i < group.Length; i++)
            {
                var rows = events.Where(row => row.Market == i).ToArray();
                int snapshots = rows.Count(row => row.Kind == PlayerEventKind.BookSnapshot);
                int changes = rows.Count(row => row.Kind == PlayerEventKind.BookDelta);
                int trades = rows.Sum(row => row.Prints?.Length ?? 0);
                int orders = rows.Sum(row => row.Orders?.Length ?? 0);
                int gaps = rows.Count(row => row.Kind is PlayerEventKind.BookGap or PlayerEventKind.TradeGap or PlayerEventKind.OrderGap);
                int depth = rows.Where(row => row.Kind == PlayerEventKind.BookSnapshot)
                    .Select(row => (row.Bids?.Length ?? 0) + (row.Asks?.Length ?? 0)).DefaultIfEmpty().Max();
                Console.WriteLine($"{group[i].Key,-38} snapshots={snapshots} levels={depth} deltas={changes} trades={trades} orders={orders} disruptions={gaps}");
                foreach (string note in rows.Select(row => row.Note).OfType<string>().Distinct().Take(5)) Console.WriteLine("  " + note);
                success &= snapshots > 0 && depth > 0 && (!entry.Info.Markets[i].OrderSnapshots || orders > 0) &&
                    (group[i].Base != "BTC" && group[i].Venue != Venue.Alpha || trades > 0) &&
                    (group[i].Venue != Venue.Alpha || changes > 0) && recorder.Status[i] is { Book: null, Trades: null };
            }
        }
        return success ? 0 : 1;
    }

    public static Task Ui(string output)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(async () =>
            {
                var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.InitializeComponent();
                try { await ExerciseControls(output); result.SetResult(); }
                catch (Exception ex) { result.SetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Send); }
            });
            Dispatcher.Run();
        }) { IsBackground = true, Name = "Market player WPF check" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task.WaitAsync(TimeSpan.FromSeconds(25));
    }

    private static async Task ExerciseControls(string output)
    {
        using var temp = Directory.CreateTempSubdirectory("tmm-player-ui-").AsDisposable();
        var library = new PlayerLibrary(temp.Path);
        var markets = new[] { new Market(Venue.Binance, "EVAAUSDT", "EVAA", "USDT", new("usdm")),
            new Market(Venue.Gate, "EVAA_USDT", "EVAA", "USDT"), new Market(Venue.Bitget, "EVAAUSDT", "EVAA", "USDT") };
        using var panel = new PlayerPanel(library, async (market, emit, ct) =>
        {
            decimal anchor = market.Market.Venue == Venue.Binance ? 2.854m : market.Market.Venue == Venue.Gate ? 2.877m : 2.861m;
            emit(new(PlayerEventKind.TradeReady));
            emit(Book(PlayerEventKind.BookSnapshot, 1, Levels(-1), Levels(1)));
            if (market.Market.Venue == Venue.Gate)
            {
                await Task.Delay(60, ct);
                emit(new(PlayerEventKind.BookGap, Note: "Проверка переподписки"));
                await Task.Delay(80, ct);
                emit(Book(PlayerEventKind.BookSnapshot, 2, Levels(-1), Levels(1)));
            }
            for (int i = 0; i < 10; i++)
            {
                emit(new(PlayerEventKind.Prints, Prints: [new(anchor + i * .0001m, 17.271m + i * 41.3m,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000, i % 2 == 0 ? PlayerSide.Buy : PlayerSide.Sell, i.ToString())]));
                await Task.Delay(8, ct);
            }
            await Task.Delay(Timeout.Infinite, ct);
            PlayerLevel[] Levels(int sign) => Enumerable.Range(1, 200).Select(i =>
                new PlayerLevel(anchor + i * .0001m * sign, (i * 372.1731m % 21938m) / (i % 5 + 1))).ToArray();
        });
        var window = new Window { Width = 1180, Height = 720, Content = panel };
        window.Show();
        try
        {
            panel.SetCatalogs(markets.ToDictionary(market => market.Source, market => new Catalog([market])));
            Find<TextBox>("Search").Text = "EVAA";
            var options = Find<WrapPanel>("MarketChoices").Children.OfType<Border>().SelectMany(card =>
                ((StackPanel)card.Child).Children.OfType<CheckBox>()).ToArray();
            Check(options.Length == 3, "The picker should show three different EVAA markets.");
            foreach (var option in options) option.IsChecked = true;
            Click("StartRecordingButton");
            Check(panel.IsRecording && library.List().Entries.Length == 0, "Recording should start from the market picker.");
            await Task.Delay(420);
            Click("StopRecordingButton");
            await WaitFor(() => Find<ListBox>("Recordings").Items.Count == 1);
            Find<ListBox>("Recordings").SelectedIndex = 0;
            Click("OpenRecordingButton");
            await WaitFor(() => Find<StackPanel>("Ladders").Children.Count == 3);
            var slider = Find<Slider>("Timeline");
            var tape = Find<ListBox>("Tape");
            slider.Value = slider.Maximum;
            await WaitFor(() => tape.Items.Count >= 12);
            window.UpdateLayout();
            Check(tape.ActualHeight > 100 && Find<StackPanel>("Ladders").Children.OfType<FrameworkElement>()
                .All(book => book.ActualWidth >= 200 && book.ActualHeight > 100), "Books and the tape should all be visible.");
            Capture("playback.png");
            slider.Value = 0;
            await WaitFor(() => tape.Items.Count == 0);
            var speed = Find<ComboBox>("Speed");
            speed.SelectedIndex = 4;
            Click("PlayButton");
            await WaitFor(() => slider.Value == slider.Maximum && tape.Items.Count >= 12);
            Capture("playback-end.png");
            Click("NewRecordingTab");
            Capture("selection.png");
        }
        finally { window.Close(); }

        T Find<T>(string name) where T : FrameworkElement => (T)panel.FindName(name);
        void Click(string name)
        {
            var button = Find<Button>(name);
            Check(button.IsEnabled, $"{name} should be enabled.");
            button.RaiseEvent(new(ButtonBase.ClickEvent));
        }
        static async Task WaitFor(Func<bool> condition)
        {
            var limit = System.Diagnostics.Stopwatch.StartNew();
            while (!condition())
            {
                Check(limit.Elapsed < TimeSpan.FromSeconds(7), "The player UI did not reach the expected state.");
                await Task.Delay(20);
            }
        }
        void Capture(string name)
        {
            Directory.CreateDirectory(output);
            window.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)panel.ActualWidth, (int)panel.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(panel);
            var image = new PngBitmapEncoder();
            image.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(output, name));
            image.Save(file);
        }
    }

    private static PlayerEvent Book(PlayerEventKind kind, long seq, PlayerLevel[] bids, PlayerLevel[] asks) =>
        new(kind, Sequence: seq, Bids: bids, Asks: asks);
    private static PlayerEvent[] ReadEvents(PlayerLibraryEntry entry)
    {
        using var file = new PlayerArchive(entry.Path);
        return Enumerable.Range(0, entry.Index.Chunks.Length).SelectMany(i => file.ReadChunk(i).Events).ToArray();
    }
    private static bool SameFrame(PlayerFrame first, PlayerFrame second) =>
        first.Tape.SequenceEqual(second.Tape) && first.Books.Zip(second.Books).All(pair =>
            pair.First.Bids.SequenceEqual(pair.Second.Bids) && pair.First.Asks.SequenceEqual(pair.Second.Asks) &&
            pair.First.BookIssue == pair.Second.BookIssue && pair.First.TradeIssue == pair.Second.TradeIssue &&
            (pair.First.Orders ?? []).SequenceEqual(pair.Second.Orders ?? []));
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    private static ScratchDirectory AsDisposable(this DirectoryInfo directory) => new(directory.FullName);
    private sealed record ScratchDirectory(string Path) : IDisposable
    {
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
