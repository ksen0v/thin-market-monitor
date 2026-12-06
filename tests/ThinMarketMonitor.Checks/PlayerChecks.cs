using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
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
        }, depthPercent: 100m);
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
                emit[0](Book(PlayerEventKind.BookDelta, i + 2, [new(100m, i + 5), new(95m, 0m),
                    ..deep.Select(level => level with { Size = i + 2 })], []));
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
            VerifyRecordingDetails(entry, other);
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
            await VerifyDepthAndTradeMinimum(library);
            VerifySimulation(spot);
            VerifyBitMartWire();
            VerifyLegacyReplay(library, spot, lighter);
            VerifyGridAndPrints(spot);
            VerifyLadderPreferences();
        }
        finally
        {
            first.Stop();
            second.Stop();
            await Task.WhenAll(first.Completion, second.Completion);
        }
    }

    private static void VerifyRecordingDetails(PlayerLibraryEntry first, PlayerLibraryEntry second)
    {
        using var temp = Directory.CreateTempSubdirectory("tmm-library-details-").AsDisposable();
        var library = new PlayerLibrary(temp.Path);
        Copy(first);
        Copy(second);
        var initiallySecond = library.List().Entries[1];
        byte[] before = SHA256.HashData(File.ReadAllBytes(initiallySecond.Path));
        library.SaveDetails(initiallySecond, new("Избранная запись", Pinned: true));
        var reopened = new PlayerLibrary(temp.Path).List().Entries;
        Check(reopened[0].Info.Id == initiallySecond.Info.Id && reopened[0].Name == "Избранная запись" &&
            reopened[0].Details.Pinned && before.SequenceEqual(SHA256.HashData(File.ReadAllBytes(initiallySecond.Path))),
            "Pinning and naming a recording must survive refresh without rewriting its archive.");
        library.SaveDetails(reopened[0], reopened[0].Details with { Pinned = false });
        Check(library.List().Entries[1].Info.Id == initiallySecond.Info.Id, "Unpinning restores chronological order.");
        library.Delete(reopened[0]);
        Check(library.List().Entries.Length == 1 && !File.Exists(initiallySecond.Path + ".json"),
            "Removing a recording deletes only the selected archive and its metadata.");

        void Copy(PlayerLibraryEntry entry)
        {
            string path = library.NewPath(entry.Info.Id);
            File.Copy(entry.Path, path);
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
            200, false, bridgeWithPrevious: true), "Aster and Alpha must bridge using pu, even when U skips update IDs.");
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

    private static void VerifyGridAndPrints(PlayerMarket spot)
    {
        var book = new PlayerBookView([new(9.24m, 4), new(7, 5)],
            [new(9.25m, 2), new(9.49m, 3), new(9.50m, 7)], null, null);
        var options = new PlayerLadderSettings(Group: 25);
        Check(PlayerAppearance.Price(.000378m, options with { CompactPrices = true }) == "(3)378" &&
            PlayerAppearance.Price(2.56130m, options with { PriceDecimals = 3 }) == "2.561" &&
            PlayerAppearance.LimitAmount(248.12) == "248" && PlayerAppearance.LimitAmount(.12) == "0" &&
            PlayerAppearance.LimitAmount(456.6) == "457" && PlayerAppearance.LimitAmount(4600) == "4.6K" &&
            PlayerAppearance.LimitAmount(400_000_000) == "400M" && PlayerAppearance.Amount(.12) == "0.12",
            "Only resting order amounts use whole amounts. Trade amounts keep their fractional part.");
        int decimalPlaces = PlayerAppearance.LadderPriceDecimals(.01m, 9.26m, 9.27m, options with { PriceDecimals = 1 });
        Check(decimalPlaces == 2 && PlayerAppearance.LadderPrice(9.50m, decimalPlaces, compact: false) == "9.50" &&
            PlayerAppearance.LadderPrice(9m, decimalPlaces, compact: false) == "9.00" &&
            PlayerAppearance.LadderPrice(.00038m, 6, compact: true) == "(3)380",
            "The ladder shares one precision for grid prices and distinct quotes, including compact zero notation.");
        var pennySettings = options with { PriceDecimals = 0 };
        int pennyPrecision = PlayerAppearance.LadderPriceDecimals(.0000001m, .0005881m, null, pennySettings);
        Check(pennyPrecision == 7 && PlayerAppearance.LadderPrice(.0005881m, pennyPrecision, compact: false) == "0.0005881" &&
            PlayerAppearance.Price(.00327m, pennySettings) == "0.00327",
            "A low-priced market stays nonzero even with one side missing and the display limit set to zero.");
        var grid = new PlayerPriceGrid(.01m);
        grid.Show(book, options, 21);
        Check(grid.Step == .25m && grid.Bucket(9.25m) == 9.25m && grid.Bucket(9.499m) == 9.25m &&
            grid.Bucket(9.50m) == 9.50m, "25 ticks must produce fixed half-open price buckets.");
        var empty = grid.RowOf(8.50m, 21);
        Check(empty.HasValue && grid.RowPrice(empty.Value, 21) == 8.50m && grid.RowOf(7m, 21) > empty,
            "The same price rows must exist across levels without orders.");
        var original = grid.Center;
        grid.Show(book with { Bids = [new(9.15m, 4), new(7, 3)] }, options, 21);
        Check(grid.Center == original, "A nearby best-price change must not move any row.");
        grid.Scroll(4);
        var panned = grid.Center;
        grid.Show(book, options, 21);
        Check(panned == original + 1m && grid.Center == panned, "Manual scrolling pans the single ribbon and keeps the selected prices.");
        grid.Recenter(21);
        Check(grid.Center == original, "Returning to the market must cancel manual scrolling.");
        Check(PlayerPriceGrid.EstimateTick(new([new(7, 2)], [new(9, 3)], null, null)) == .01m,
            "A sparse legacy depth must not mistake the distance between occupied quotes for a tick.");

        var cat = new PlayerPriceGrid(.00001m);
        var catBook = new PlayerBookView([new(.01255m, 4)], [new(.01256m, 2), new(.01257m, 3)], null, null);
        cat.Show(catBook, options with { Group = 1, PriceTick = .001m }, 31);
        Check(cat.Step == .00001m && cat.RowOf(.01256m, 31) - cat.RowOf(.01257m, 31) == 1,
            "The recorded exchange tick must take priority over a legacy fallback.");
        cat.Show(catBook, options with { Group = 10 }, 31);
        Check(cat.Step == .0001m && PlayerLadder.Number(cat.Bucket(.01256m)) == "0.0125" &&
            PlayerLadder.Number(cat.Bucket(.01264m)) == "0.0126", "CAT at 10x must use the exchange tick without trailing zeroes.");
        var wide = new PlayerPriceGrid(.01m);
        var wideBook = new PlayerBookView([new(100, 4)], [new(120, 4)], null, null);
        var percent = options with { Percent = 2m, Aggregation = PlayerAggregation.Percent };
        wide.Show(wideBook, percent, 40);
        Check(wide.RowOf(120m, 40) == 19 && wide.RowOf(100m, 40) == 20 &&
            wide.RowOf(122.40m, 40) == 0 && wide.RowOf(98m, 40) == 39 &&
            wide.RowPrice(0, 40) == 122.40m && wide.RowPrice(39, 40) == 98m &&
            wide.RowOf(122.41m, 40) == null && wide.RowOf(97.99m, 40) == null,
            "The full percent band must start at each quote, excluding the spread and any prices outside the band.");
        wide.Scroll(4);
        Check(wide.RowOf(120m, 40) == 23 && wide.RowOf(100m, 40) == 24 && wide.RowOf(122.41m, 40) != null,
            "Panning must move both sides together and expose levels beyond the centered display band.");
        wide.Recenter(40);
        Check(wide.RowOf(100m, 40) == 20, "Centering must return to the two best quotes.");

        var tracking = new PlayerPriceGrid(.01m);
        var ticks = options with { Group = 1 };
        tracking.Show(Quotes(9.99m, 10.01m), ticks, 21);
        tracking.Show(Quotes(10.08m, 10.10m), ticks, 21);
        Check(tracking.Center == 10m, "Autocenter must keep the original tick rows while both quotes are still visible.");
        tracking.Show(Quotes(10.09m, 10.11m), ticks, 21);
        Check(tracking.Center == 10.10m, "Autocenter must follow the market after the best ask leaves the tick rows.");
        var trackingPercent = new PlayerPriceGrid(.01m);
        trackingPercent.Show(Quotes(100, 101), percent, 40);
        trackingPercent.Show(Quotes(101.80m, 102), percent, 40);
        Check(trackingPercent.Center == 100.5m && trackingPercent.RowPrice(19, 40) == 101m,
            "The percent grid must stay anchored while moving quotes are still inside its visible range.");
        trackingPercent.Show(Quotes(103, 103.10m), percent, 40);
        Check(trackingPercent.Center == 103.05m && trackingPercent.RowPrice(19, 40) == 103.10m,
            "The percent grid must follow when the market leaves its visible range.");

        static PlayerBookView Quotes(decimal bid, decimal ask) => new([new(bid, 1)], [new(ask, 1)], null, null);

        var market = new PlayerVolume(spot);
        var tape = new PlayerTapeSeries();
        var first = new PlayerTapeRow(0, 100, new(9.25m, 2, 500, PlayerSide.Buy, "first", BidOrder: "sweep"));
        var next = new PlayerTapeRow(0, 110, new(9.75m, 3, 500, PlayerSide.Buy, "next", BidOrder: "sweep"));
        tape.Read([next, first], 120, grid.Bucket, options, market);
        var sweep = tape.Ticks.Single();
        Check(sweep.Low == 9.25m && sweep.High == 9.75m && sweep.Levels == 2 && sweep.From == 100 &&
            PlayerTapeSeries.Width(sweep, 16) == 32, "Only the two observed executed buckets determine the horizontal size.");
        var later = new PlayerTapeRow(0, 200, new(9.75m, 300, 600, PlayerSide.Buy, "later"));
        tape.Read([later, next, first], 200, grid.Bucket, options, market);
        var past = tape.Ticks.Last();
        Check(past == sweep && tape.Ticks.First().Levels == 1 && PlayerTapeSeries.Width(tape.Ticks.First(), 16) == 16 &&
            PlayerTapeSeries.RightEdge(120, (200d - past.From) / PlayerState.TradeWindow, PlayerTapeMotion.Normal) <
            PlayerTapeSeries.RightEdge(120, (120d - sweep.From) / PlayerState.TradeWindow, PlayerTapeMotion.Normal),
            "A large later trade must leave the past footprint unchanged and let time move it left.");
        var earlier = first with { At = 10, Print = new(9m, 135, 400, PlayerSide.Buy, "earlier") };
        tape.Read([later, next, first, earlier], 200, grid.Bucket, options with { TradeMinimum = 1000 }, market);
        Check(tape.Ticks.Count == 3 && !tape.Ticks[0].Hidden && tape.Ticks[1].Hidden && !tape.Ticks[2].Hidden &&
            tape.Trace.Select(sample => sample.Row).SequenceEqual(new[] { later, next, first, earlier }) &&
            tape.Trace.Select(sample => sample.Visible.HasValue).SequenceEqual(new[] { true, false, false, true }),
            "The trace must start and end at visible bubbles and keep the prices of filtered executions between them.");

        var rekt = new PlayerVolume(spot with
        {
            Market = new(Venue.KuCoin, "10000REKTUSDTM", "10000REKT", "USDT", new("contract", 1000))
        });
        var small = new PlayerTapeRow(0, 110, new(.000588m, 2, 500, PlayerSide.Buy, "small"));
        var sameTime = new PlayerTapeRow(0, 120, new(.000588m, 50, 500, PlayerSide.Buy, "independent"));
        tape.Read([sameTime, small], 120, price => price, options, rekt);
        Check(tape.Ticks.Count == 2 && Math.Abs(tape.Ticks[1].Dollars - 1.176) < .000001 &&
            PlayerAppearance.Amount(tape.Ticks[1].Amount) == "1.18" && PlayerAppearance.LimitAmount(tape.Ticks[1].Amount) == "1" &&
            PlayerAppearance.LimitAmount(.49) == "0",
            "KuCoin contract counts convert to actual USDT, with no merging of unrelated prints at the same timestamp.");
        tape.Read([small], 120, price => price, options with { TradeMinimum = 1.18m }, rekt);
        Check(tape.Ticks.Single().Hidden, "Rounding display values must leave the trade threshold exact.");
    }

    private static void VerifyLadderPreferences()
    {
        var btc = new Market(Venue.Binance, "BTCUSDT", "BTC", "USDT", new("usdm"));
        var eth = new Market(Venue.Binance, "ETHUSDT", "ETH", "USDT", new("usdm"));
        var spot = new Market(Venue.Binance, "BTCUSDT", "BTC", "USDT");
        var other = new Market(Venue.Gate, "BTC_USDT", "BTC", "USDT", new("futures/usdt"));
        var settings = Settings.Deserialize(JsonSerializer.Serialize(new Settings
        {
            PlayerLadders = new() { [btc.Key] = new(Group: 25, FullCell: 2000, TradeMinimum: 50, TradeMinimumUnit: "$") }
        }));
        var preferences = settings.PlayerPreferences;
        Check(preferences.Get(btc) is { Group: 25, FullCell: 2000, TapeUnit: PlayerAmountUnit.Dollars }, "Legacy preferences must migrate.");
        preferences.Set(btc, PlayerSetting.FullCell, new(FullCell: 15_000), PlayerSettingScope.Source);
        Check(preferences.Get(btc) is { Group: 25, FullCell: 15_000, TradeMinimum: 50 } &&
            preferences.Get(eth).FullCell == 15_000 && preferences.Get(spot).FullCell == 10_000 &&
            preferences.Get(other).FullCell == 10_000, "A source broadcast must change only the selected field, including future instruments.");
        preferences.Set(eth, PlayerSetting.FullCell, new(FullCell: 18_000), PlayerSettingScope.Instrument);
        preferences.Set(btc, PlayerSetting.FullCell, new(FullCell: 25_000), PlayerSettingScope.All);
        preferences.Set(btc, PlayerSetting.BestBidColor, new() { Colors = new() { [PlayerSetting.BestBidColor] = "#48AD78" } },
            PlayerSettingScope.Source);
        preferences.Set(btc, PlayerSetting.TapePercent, new() { TapePercent = 62 }, PlayerSettingScope.Instrument);
        preferences.Set(btc, PlayerSetting.ClosePositionShortcut, new() { ClosePositionShortcut = new(Key.F8, ModifierKeys.Control) },
            PlayerSettingScope.All);
        preferences.Set(btc, PlayerSetting.BookFontFamily, new() { BookFontFamily = "Segoe UI" }, PlayerSettingScope.All);
        preferences.Set(btc, PlayerSetting.BookScale, new() { BookScale = 75 }, PlayerSettingScope.All);
        var customizedSizes = preferences.Get(btc).WithWorkingVolume(PlayerAmountUnit.Dollars, 0, 7.5m);
        preferences.Set(btc, PlayerSetting.DollarPresets, customizedSizes, PlayerSettingScope.Instrument);
        Check(preferences.Get(btc).WorkingVolumes(PlayerAmountUnit.Dollars)[0] == 7.5m &&
            preferences.Get(eth).WorkingVolumes(PlayerAmountUnit.Dollars)[0] == 5,
            "A local slot edit applies only to the selected ladder.");
        preferences.SetForAll(PlayerSetting.DollarPresets, new() { DollarPresets = "1 5 5 25 100 200" });
        var restored = Settings.Deserialize(JsonSerializer.Serialize(settings)).PlayerPreferences;
        Check(new[] { btc, eth, spot, other }.All(market => restored.Get(market).FullCell == 25_000) &&
            restored.Get(btc).Group == 25 && restored.Get(btc).TradeMinimum == 50,
            "An all-market broadcast must replace only that field and survive reload.");
        Check(restored.Get(eth).Color(PlayerSetting.BestBidColor) == "#48AD78" &&
            restored.Get(spot).Color(PlayerSetting.BestBidColor) != "#48AD78" &&
            restored.Get(btc).TapePercent == 62 && restored.Get(eth).TapePercent == 43 &&
            restored.Get(spot).ClosePositionShortcut == new PlayerShortcut(Key.F8, ModifierKeys.Control) &&
            restored.Get(spot) is { BookScale: 75, BookFontFamily: "Segoe UI" },
            "Palette scope, split, global display options and shortcut must survive settings reload.");
        Check(new[] { btc, eth, spot }.All(market => restored.Get(market).WorkingVolumes(PlayerAmountUnit.Dollars)
            .SequenceEqual(new[] { 1m, 5m, 5m, 25m, 100m })),
            "Common working volumes update all five slots, including markets with older overrides.");
        Check(PlayerAppearance.Ticker(btc) == "BTCUSDT" && PlayerAppearance.Ticker(spot) == "BTC/USDT" &&
            PlayerAppearance.Ticker(new(Venue.KuCoin, "XBTUSDTM", "BTC", "USDT", new("contract", NativeBase: "XBT"))) == "BTCUSDT" &&
            PlayerAppearance.Ticker(new(Venue.KuCoin, "10000REKTUSDTM", "REKT", "USDT",
                new("contract", NativeBase: "10000REKT"))) == "10000REKTUSDT",
            "A ladder ticker formats the market segment without dropping a contract denomination.");
    }

    private static async Task VerifyDepthAndTradeMinimum(PlayerLibrary library)
    {
        var markets = Enumerable.Range(0, 12).Select(i =>
            PlayerStreams.Describe(new(Venue.Binance, $"BTC-{i}", "BTC", "USDT"))! with { TradeMinimum = i == 0 ? 10 : 0 })
            .ToArray();
        var emitters = markets.Select(_ => new TaskCompletionSource<Action<PlayerEvent>>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var recorder = new PlayerRecorder(library, "BTC", markets, async (source, emit, ct) =>
        {
            emitters[Array.IndexOf(markets, source)].SetResult(emit);
            await Task.Delay(Timeout.Infinite, ct);
        });
        try
        {
            var emit = await Task.WhenAll(emitters.Select(t => t.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            foreach (var publish in emit)
            {
                publish(new(PlayerEventKind.TradeReady));
                publish(Book(PlayerEventKind.BookSnapshot, 1, [new(100, 4), new(99, 5), new(98, 9), new(97, 3)],
                    [new(101, 2), new(102, 3), new(103, 4)]));
            }
            await Task.Delay(4);
            var small = new PlayerPrint(100, .09m, 1_798_000_000_000_000, PlayerSide.Sell, "small");
            var enough = small with { Size = .1m, Id = "enough" };
            emit[0](new(PlayerEventKind.Prints, Prints: [small, enough]));
            emit[1](new(PlayerEventKind.Prints, Prints: [small]));
            emit[0](Book(PlayerEventKind.BookDelta, 2, [new(100, 0), new(99, 0)], []));
            await Task.Delay(4);
            emit[0](Book(PlayerEventKind.BookDelta, 3, [new(100, 6)], []));
            recorder.Stop();
            var archived = await recorder.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Check(archived.Info.Markets.Length == 12 && archived.Info.DepthPercent == 2 && archived.Info.Markets[0].TradeMinimum == 10,
                "The archive must retain more than eight markets and store the default depth and trade minimum.");
            var events = ReadEvents(archived);
            var updates = events.Where(e => e.Market == 0 && e.Kind == PlayerEventKind.BookDelta).ToArray();
            using var replay = new PlayerReplay(archived.Path);
            var mid = replay.MoveTo(updates[0].At);
            Check(mid.Books[0].Bids.SequenceEqual(new[] { new PlayerLevel(98, 9), new PlayerLevel(97, 3) }) &&
                mid.Books[0].Asks.Select(x => x.Price).SequenceEqual(new[] { 101m, 102m, 103m }),
                "A moving depth window must restore known levels that entered its price range.");
            var end = replay.MoveTo(archived.Index.Duration);
            Check(end.Books[0].Bids.SequenceEqual(new[] { new PlayerLevel(100, 6), new PlayerLevel(98, 9) }) &&
                end.Books[0].Asks.Select(x => x.Price).SequenceEqual(new[] { 101m, 102m, 103m }) &&
                end.Books.All(book => book.BookIssue == null), "All depth windows must restore independently on seek.");
            Check(events.Where(e => e.Kind == PlayerEventKind.Prints).SelectMany(e => e.Prints!).Select(t => t.Id)
                .SequenceEqual(new[] { "enough", "small" }), "The recording filter must use each market's own threshold.");
            Check(end.Tape.Select(row => row.Market).Distinct().Count() == 2, "Markets must keep separate prints.");
        }
        finally
        {
            recorder.Stop();
            await recorder.Completion;
        }
    }

    private static void VerifySimulation(PlayerMarket spot)
    {
        var book = new PlayerBookView([new(99, 3)], [new(101, 1), new(102, 1)], null, null);
        var sim = new PlayerSimulation([spot]);
        var actions = new[] { PlayerSimAction.FromClick(BookSide.Ask, false), PlayerSimAction.FromClick(BookSide.Ask, true),
            PlayerSimAction.FromClick(BookSide.Bid, false), PlayerSimAction.FromClick(BookSide.Bid, true) };
        Check(actions.SequenceEqual(new PlayerSimAction[] { new(PlayerSide.Buy, true), new(PlayerSide.Sell, false),
            new(PlayerSide.Buy, false), new(PlayerSide.Sell, true) }), "Ask and bid clicks must route to the four requested actions.");
        Check(sim.Enter(0, 10, actions[0], 102, 250, book) && sim.View(0, 10) is { Side: PlayerSide.Buy, Price: 101.5m, Pending: false },
            "A market buy must use the recorded ask liquidity and show a partial fill at its weighted average.");
        Check(sim.Enter(0, 15, actions[3], 99, 100, book) && sim.View(0, 15) is { Side: PlayerSide.Sell, Price: 99m },
            "A market sell must use bids.");
        Check(sim.Enter(0, 20, actions[2], 99, 100, book), "A bid click must submit a simulated buy limit.");
        sim.Advance(23, [Print(21, 99, PlayerSide.Sell), Print(22, 98, PlayerSide.Buy), Print(23, 98, PlayerSide.Sell, .5m)]);
        Check(sim.View(0, 20) is { Pending: true } && sim.View(0, 23)?.Text.Contains("частично", StringComparison.Ordinal) == true,
            "A buy limit must fill only from later sell prints beyond its price.");
        sim.Advance(30, [Print(29, 98, PlayerSide.Sell)]);
        Check(sim.View(0, 30) is { Pending: false, Price: 99m } && sim.View(0, 21) is { Pending: true },
            "Rewind must remove fills occurring after the current time.");
        Check(sim.Enter(0, 31, actions[1], 101, 100, book), "An ask click must submit a simulated sell limit.");
        sim.Advance(40, [Print(38, 102, PlayerSide.Buy)]);
        Check(sim.View(0, 40) is { Pending: false, Side: PlayerSide.Sell, Price: 101m }, "A subsequent buy print fills the sell limit.");
        var inverse = new PlayerVolume(spot with
        {
            Market = new(Venue.Binance, "BTCUSD_PERP", "BTC", "USD", new("coinm", 100, QuantityUnit.Quote))
        });
        Check(inverse.Dollars(50_000, 3) == 300 && inverse.Coins(50_000, 3) == .006, "Coin-margined volume must use the face value.");

        var position = new PlayerSimulation([spot]);
        var buy = actions[0] with { Unit = PlayerAmountUnit.Coins };
        var sell = actions[3] with { Unit = PlayerAmountUnit.Coins };
        var nextBook = new PlayerBookView([new(109, 20)], [new(110, 20)], null, null);
        var exitBook = new PlayerBookView([new(114, 20)], [new(115, 20)], null, null);
        Check(position.Enter(0, 10, buy, 101, 1, book) && position.Enter(0, 20, buy, 110, 1, nextBook),
            "Simulated market buys can add to a position.");
        Check(position.View(0, 20, exitBook)?.Position is { Entry: 105.5m, Exit: 114m, Coins: 2, Profit: 17 },
            "An equal add must move average entry halfway and PnL must use the best bid for a long.");
        Check(position.Enter(0, 30, sell, 114, .5m, exitBook) &&
            position.View(0, 30, exitBook)?.Position is { Coins: 1.5, Entry: 107m, Profit: var profit } &&
            Math.Abs(profit!.Value - 17) < .000001,
            "A partial close must keep realized PnL while updating the average cost of the remaining lots.");
        Check(position.View(0, 15, exitBook)?.Position is { Entry: 101m, Coins: 1 } &&
            position.View(0, 30, exitBook with { BookIssue = "Gap" })?.Position is { Exit: null, Profit: null },
            "Rewind must restore the position and a gap must not invent a liquidation price.");
        Check(position.Enter(0, 40, sell, 114, 2, exitBook) &&
            position.View(0, 40, exitBook)?.Position is { Side: PlayerSide.Sell, Entry: 114m, Exit: 115m, Coins: .5, Profit: -.5 },
            "Closing the long and overselling must open a short marked against the best ask.");
        Check(position.Enter(0, 50, buy, 115, .5m, exitBook) && position.View(0, 50, exitBook)?.Position == null,
            "The position disappears after a complete close.");

        var scaleOut = new PlayerSimulation([spot]);
        var entryBook = new PlayerBookView([new(94, 10)], [new(95, 10)], null, null);
        var markBook = new PlayerBookView([new(100, 10)], [new(101, 10)], null, null);
        Check(scaleOut.Enter(0, 10, buy, 95, 2, entryBook) &&
            scaleOut.View(0, 10, markBook)?.Position is { Profit: 10, BreakEven: 95m },
            "An open $200 position with $10 profit breaks even five percent below the mark.");
        Check(scaleOut.Enter(0, 20, sell, 100, 1, markBook) &&
            scaleOut.View(0, 20, markBook)?.Position is { Profit: 10, BreakEven: 90m, Dollars: 100 },
            "After closing half, the same $10 total PnL spans ten percent of the remaining $100.");
        Check(scaleOut.View(0, 20, markBook with { Bids = [new(90, 10)] })?.Position?.Profit == 0,
            "At the updated break-even price PnL returns to zero across the entire trade.");
        Check(scaleOut.ClosePosition(0, 30, markBook with { Bids = [new(100, .25m)] }) &&
            scaleOut.View(0, 30, markBook)?.Position is { Coins: .75, Profit: 10 } &&
            scaleOut.ClosePosition(0, 40, markBook) && scaleOut.View(0, 40, markBook)?.Position == null,
            "Close position consumes recorded liquidity and leaves the unavailable part open for a later close.");
        var shortTrade = new PlayerSimulation([spot]);
        Check(shortTrade.Enter(0, 10, sell, 105, 2, new([new(105, 10)], [new(106, 10)], null, null)) &&
            shortTrade.Enter(0, 20, buy, 100, 1, new([new(99, 10)], [new(100, 10)], null, null)) &&
            shortTrade.View(0, 20, new([new(99, 10)], [new(100, 10)], null, null))?.Position is
                { Side: PlayerSide.Sell, Profit: 10, BreakEven: 110m },
            "Realized profit moves a partially covered short's break-even upward.");
        Check(shortTrade.Enter(0, 30, actions[1], 120, 10, markBook) &&
            shortTrade.Enter(0, 31, actions[1], 121, 10, markBook), "Multiple price levels can have pending limits.");
        var limits = shortTrade.View(0, 31)?.Limits ?? [];
        shortTrade.Cancel(0, 32, limits.Single(limit => limit.Price == 120m).Id);
        Check(shortTrade.View(0, 32)?.Limits is [{ Price: 121m }], "Canceling a row must keep the other limit active.");

        static PlayerEvent Print(long at, decimal price, PlayerSide side, decimal size = 2m) =>
            new(PlayerEventKind.Prints, At: at, Prints: [new(price, size, 1, side)]);
    }

    private static void VerifyBitMartWire()
    {
        using var snapshot = JsonDocument.Parse("""
            {"symbol":"BTC_USDT","asks":[["110","7"]],"bids":[["101","6"]],"ms_t":1796350000000,"type":"snapshot","version":60}
            """);
        using var delta = JsonDocument.Parse("""
            {"symbol":"BTCUSDT","asks":[],"bids":[{"price":"100","vol":"0"}],"ms_t":1796350000001,"type":"update","version":61}
            """);
        using var trade = JsonDocument.Parse("""
            {"symbol":"BTCUSDT","deal_price":"100","deal_vol":"131","m":false,"trade_id":3000001782950957,"created_at":"2026-12-04T03:34:09.454113642Z"}
            """);
        var parsed = PlayerStreams.DecodeBitMartBook(snapshot.RootElement, true);
        var changed = PlayerStreams.DecodeBitMartBook(delta.RootElement, false);
        Check(parsed is { Kind: PlayerEventKind.BookSnapshot, Sequence: 60 } &&
            PlayerStreams.ApplyRange(changed, parsed.Sequence!.Value) && changed.Bids?.Single().Size == 0,
            "BitMart spot snapshots and futures updates must preserve levels, versions and deletions.");
        Check(PlayerStreams.DecodeBitMartTrade(trade.RootElement, false) is
            { Side: PlayerSide.Buy, Id: "3000001782950957", Size: 131, ExchangeTime: > 0 },
            "BitMart futures trades must preserve maker direction, timestamp and ID.");
    }

    private static void VerifyLegacyReplay(PlayerLibrary library, PlayerMarket spot, PlayerMarket lighter)
    {
        PlayerMarket[] markets = [spot, lighter];
        var archive = new PlayerRecordingInfo(Guid.NewGuid(), "BTC", DateTimeOffset.UtcNow, markets);
        string path = library.NewPath(archive.Id);
        var state = new PlayerState(markets);
        var seed = state.Frame();
        var start = Book(PlayerEventKind.BookSnapshot, 1, [new(100, 1), new(10, 2)], [new(101, 3)]) with { At = 1 };
        var quiet = new PlayerEvent(PlayerEventKind.Prints, Market: 1, At: 2, Prints: [new(101, 1, 1, PlayerSide.Buy, "quiet")]);
        var busy = new PlayerEvent(PlayerEventKind.Prints, At: 3, Prints: [new(100, 1, 2, PlayerSide.Sell, "busy")]);
        state.Apply(start);
        state.Apply(quiet);
        using (var stream = File.Create(path))
        using (var writer = new BinaryWriter(stream))
        {
            PlayerArchive.WriteHeader(writer, archive);
            long first = stream.Position;
            PlayerArchive.WriteChunk(writer, new(seed, [start, quiet]));
            long second = stream.Position;
            PlayerArchive.WriteChunk(writer, new(state.Frame() with { Tape = [] }, [busy]));
            PlayerArchive.WriteIndex(writer, new(3, 3, [new(1, first), new(3, second)], [], null));
        }
        using var replay = new PlayerReplay(path);
        var end = replay.MoveTo(3);
        Check(end.Books[0].Bids.Last().Price == 10 && end.Tape.Select(row => row.Print.Id).SequenceEqual(new[] { "busy", "quiet" }),
            "A legacy seek must keep unprojected depth and reconstruct each recent tape.");
        Check(replay.PrintsBetween(1, 3).SelectMany(row => row.Prints!).Select(t => t.Id).SequenceEqual(new[] { "quiet", "busy" }),
            "Simulated limits must see the archived prints in journal order across checkpoint boundaries.");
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
            new(Venue.Aster, "BTCUSDT", "BTC", "USDT"),
            new(Venue.Aster, "BTCUSDT", "BTC", "USDT", new("usdm")),
            new(Venue.BitMart, "BTC_USDT", "BTC", "USDT"),
            new(Venue.BitMart, "BTCUSDT", "BTC", "USDT", new("usdm", .001)),
            new(Venue.Aster, "EVAAUSDT", "EVAA", "USDT"),
            new(Venue.Aster, "EVAAUSDT", "EVAA", "USDT", new("usdm")),
            new(Venue.Alpha, "ALPHA_409USDT", "EVAA", "USDT"),
            new(Venue.Gate, "EVAA_USDT", "EVAA", "USDT"),
            new(Venue.Bitget, "EVAAUSDT", "EVAA", "USDT"),
            new(Venue.KuCoin, "EVAA-USDT", "EVAA", "USDT")
        };
        if (scope != null)
            all = all.Where(market => scope.Split(',').Contains(market.Venue.ToString(), StringComparer.OrdinalIgnoreCase)).ToArray();
        Check(all.Length > 0, "Select an exchange from the live player probes.");
        if (all.Any(market => market.Venue is Venue.BitMart or Venue.Aster))
        {
            var venues = all.Select(market => market.Venue).Distinct().ToHashSet();
            await Task.WhenAll(ExchangeApi.AdditionalPlayerSources.Where(source => venues.Contains(source.Venue)).Select(async source =>
            {
                var catalog = await api.LoadCatalog(source, CancellationToken.None);
                Console.WriteLine($"{source.Label}: catalog={catalog.Markets.Count} {catalog.Error}");
                if (source.Venue == Venue.Aster)
                    Check(catalog.Markets.Any(market => market.Symbol == "EVAAUSDT"), $"{source.Label} did not list EVAA.");
                if (source.Venue == Venue.BitMart)
                {
                    var fallback = await PlayerStreams.FindBitMartMarkets(source, "BTC", ["USDT"], CancellationToken.None);
                    Check(fallback.Any(market => market.Quote == "USDT"), $"{source.Label} did not confirm the fallback BTC/USDT.");
                    Console.WriteLine($"{source.Label}: public lookup={string.Join(", ", fallback.Select(market => market.Symbol))}");
                }
            }));
        }
        bool success = true;
        foreach (var group in all.GroupBy(market => market.Base).Select(asset => asset.ToArray()))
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
                var linear = new PlayerState(entry.Info.Markets, projected: true);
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
                    (group[i].Venue == Venue.Aster && group[i].Contract == null && group[i].Base == "BTC" ||
                        group[i].Base != "BTC" && group[i].Venue is not (Venue.Alpha or Venue.Aster) || trades > 0) &&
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
        var markets = new[] { new Market(Venue.Binance, "EVAAUSDT", "EVAA", "USDT", new("usdm")) { PriceTick = .0001m },
            new Market(Venue.Gate, "EVAA_USDT", "EVAA", "USDT"), new Market(Venue.Bitget, "EVAAUSDT", "EVAA", "USDT") };
        var settings = new Settings();
        settings.PlayerPreferences.Set(markets[0], PlayerSetting.Dollars, new(Dollars: true), PlayerSettingScope.Instrument);
        settings.PlayerPreferences.Set(markets[0], PlayerSetting.TradeMinimum, new(TradeMinimum: 500), PlayerSettingScope.Instrument);
        settings.PlayerPreferences.Set(markets[0], PlayerSetting.Group, new(Group: 25), PlayerSettingScope.Instrument);
        settings.PlayerPreferences.Set(markets[0], PlayerSetting.Aggregation,
            new() { Aggregation = PlayerAggregation.Percent }, PlayerSettingScope.Instrument);
        settings.PlayerPreferences.Set(markets[1], PlayerSetting.Group, new(Group: 10), PlayerSettingScope.Source);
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
        }, settings);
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
            var depth = Find<TextBox>("DepthInput");
            Check(depth.Text == "2", "The default recording depth must be 2%.");
            depth.Text = "0";
            Check(!Find<Button>("StartRecordingButton").IsEnabled, "An invalid depth must block recording.");
            depth.Text = "1,5";
            var minimum = Find<WrapPanel>("MarketChoices").Children.OfType<Border>().SelectMany(card =>
                ((StackPanel)card.Child).Children.OfType<DockPanel>()).SelectMany(row => row.Children.OfType<TextBox>()).First();
            minimum.Text = "порог";
            Check(!Find<Button>("StartRecordingButton").IsEnabled, "An invalid minimum must block recording for the selected market.");
            minimum.Text = "150";
            Click("StartRecordingButton");
            Check(panel.IsRecording && library.List().Entries.Length == 0 && settings.PlayerDepthPercent == 1.5m &&
                settings.PlayerTradeMinimums[markets[0].Key] == 150, "Recording should start and remember its settings.");
            await Task.Delay(420);
            Click("StopRecordingButton");
            await WaitFor(() => Find<ListBox>("Recordings").Items.Count == 1);
            var recordings = Find<ListBox>("Recordings");
            recordings.UpdateLayout();
            Check(Children<TextBlock>(recordings).Count(text => text.Text == "S") == 2 &&
                Children<TextBlock>(recordings).Count(text => text.Text == "F") == 1 &&
                Children<Image>(recordings).Count() == 3, "The library must show a segment letter and logo for each exchange segment.");
            Capture("library-badges.png");
            Find<ListBox>("Recordings").SelectedIndex = 0;
            Click("OpenRecordingButton");
            var board = Find<Grid>("Ladders");
            await WaitFor(() => board.Children.OfType<PlayerLadder>().Count() == 3);
            var slider = Find<Slider>("Timeline");
            var ladders = board.Children.OfType<PlayerLadder>().ToArray();
            slider.Value = slider.Maximum;
            await WaitFor(() => ladders.All(ladder => ladder.VisiblePrintCount > 0));
            window.UpdateLayout();
            var drawer = Find<Border>("Drawer");
            Check(drawer.Visibility == Visibility.Collapsed, "Opening a recording must collapse the right drawer.");
            Click("OpenDrawerButton");
            await WaitFor(() => drawer.Visibility == Visibility.Visible);
            Check(board.Children.OfType<PlayerLadder>().SequenceEqual(ladders),
                "The library drawer must open without replacing the active recording.");
            Children<Button>(drawer).Single(button => AutomationProperties.GetName(button) == "Свернуть меню плеера")
                .RaiseEvent(new(ButtonBase.ClickEvent));
            Check(ladders.All(book => book.ActualWidth >= 200 && book.ActualHeight > 100) &&
                ladders[0].VisiblePrintCount < ladders[1].VisiblePrintCount, "Each ladder must have its own trade display filter.");
            var plot = Children<PlayerLadderPlot>(ladders[0]).Single();
            var amounts = Children<Button>(ladders[0])
                .Where(button => AutomationProperties.GetName(button).StartsWith("Рабочий объём ", StringComparison.Ordinal)).ToArray();
            Check(amounts.Length == 5, "There must be five working amount buttons in the ladder.");
            amounts[2].RaiseEvent(new(ButtonBase.ClickEvent));
            Check(plot.Options.OrderDollars == 25 && AutomationProperties.GetItemStatus(amounts[2]) == "Выбран",
                "An amount button sets the amount for the ladder's next simulated entry.");
            var groups = Children<Button>(ladders[0]).Single(button => AutomationProperties.GetName(button) == "Сжатие стакана").ContextMenu;
            Check(plot.Options.Dollars, "The saved dollar display applies to its market.");
            panel.RefreshPreferences();
            Check(ladders.All(ladder => Children<PlayerLadderPlot>(ladder).Single().Options is
                { Aggregation: PlayerAggregation.Ticks, Group: 1 }), "Old market and exchange preferences must not override opening at 1×.");
            ((MenuItem)groups.Items[4]).RaiseEvent(new(MenuItem.ClickEvent));
            Check(plot.Step == .0025m && settings.PlayerPreferences.Get(markets[0]).Group == 25,
                "The chosen factor must multiply the archived exchange tick.");
            panel.RefreshPreferences();
            Check(plot.Options.Group == 25 && Children<PlayerLadderPlot>(ladders[1]).Single().Options.Group == 1,
                "Refreshing other settings must preserve active compression in each ladder.");
            var percentMenu = groups.Items.OfType<MenuItem>().Last();
            percentMenu.Items.OfType<MenuItem>().First().RaiseEvent(new(MenuItem.ClickEvent));
            Check(plot.Options.Aggregation == PlayerAggregation.Percent, "The open ladder can switch to percent compression.");
            Check(!Children<ScrollBar>(board).Any() && !Children<CheckBox>(ladders[0]).Any() &&
                !Children<TextBlock>(ladders[0]).Any(block => block.Text.StartsWith("L2") || block.Text is "Спред" or "Сделки"),
                "The board must have no scroll controls or permanent book labels.");
            var close = Children<Button>(ladders[0]).Single(button => AutomationProperties.GetName(button).StartsWith("Закрыть стакан"));
            close.RaiseEvent(new(ButtonBase.ClickEvent));
            window.UpdateLayout();
            Check(ladders[0].Visibility == Visibility.Collapsed && Math.Abs(ladders[1].ActualWidth - (board.ActualWidth - 3) / 2) < 2,
                "Closing one ladder must expand the others to use the whole board.");
            var item = (MenuItem)Find<Button>("LadderChoices").ContextMenu.Items[0];
            item.IsChecked = true;
            item.RaiseEvent(new(MenuItem.ClickEvent));
            Check(ladders[0].Visibility == Visibility.Visible && ladders[0].VisiblePrintCount > 0 &&
                plot.Options is { Aggregation: PlayerAggregation.Ticks, Group: 1 } && plot.Step == .0001m,
                "Reopening a ladder must restore its current book and own prints at 1×.");
            panel.MoveLadder(ladders[0], ladders[2], after: true);
            window.UpdateLayout();
            Check(board.Children.OfType<PlayerLadder>().Last() == ladders[0] &&
                Math.Abs(ladders[0].ActualWidth - (board.ActualWidth - 6) / 3) < 2, "Reordering must keep the equal fitted layout.");
            var editor = new PlayerOptionsEditor(settings.PlayerPreferences.Get(markets[0]), markets[0].Source, (field, next, scope) =>
            {
                settings.PlayerPreferences.Set(markets[0], field, next, scope);
                panel.RefreshPreferences();
            });
            var scaleRow = editor.Children.OfType<DockPanel>().Single(row => row.Children.OfType<TextBox>()
                .Any(input => AutomationProperties.GetName(input) == "Полная полоса, $"));
            scaleRow.Children.OfType<TextBox>().Single().Text = "12 000";
            var transfer = scaleRow.Children.OfType<Button>().Single();
            ((MenuItem)transfer.ContextMenu.Items[1]).RaiseEvent(new(MenuItem.ClickEvent));
            Check(ladders.All(ladder => Children<PlayerLadderPlot>(ladder).Single().Options.FullCell == 12_000) && plot.Options.Dollars,
                "The per-field menu must propagate a single value to the open ladders.");
            Capture("playback.png");
            string path = library.List().Entries.Single().Path;
            var before = SHA256.HashData(File.ReadAllBytes(path));
            double top = Math.Floor((plot.ActualHeight - plot.VisibleRows * PlayerLadderPlot.RowHeight) / 2);
            var ask = Enumerable.Range(0, plot.VisibleRows).Select(i => new Point(plot.ActualWidth - 8, top + (i + .5) * PlayerLadderPlot.RowHeight))
                .First(point => plot.LevelAt(point) is { Side: BookSide.Ask, Volume.Levels: > 0 });
            Check(!ladders[0].TrySimulateAt(new(10, ask.Y), MouseButton.Left) &&
                ladders[0].TrySimulateAt(ask, MouseButton.Left) && plot.Mark?.Position?.Side == PlayerSide.Buy && plot.ToolTip == null,
                "The ordinary ladder hit test must route only a price-column click to the simulated market entry.");
            Capture("simulation.png");
            Check(ladders[0].TrySimulateAt(ask, MouseButton.Right) && plot.Mark is { Pending: true, Side: PlayerSide.Sell },
                "A right-click on ask must place a sell limit.");
            window.UpdateLayout();
            top = Math.Floor((plot.ActualHeight - plot.VisibleRows * PlayerLadderPlot.RowHeight) / 2);
            var hover = Enumerable.Range(0, plot.VisibleRows)
                .Select(i => new Point(plot.ActualWidth - 8, top + (i + .5) * PlayerLadderPlot.RowHeight))
                .First(point => plot.HoverMeasure(point) is { Distance: 0 });
            plot.Hover(hover);
            Check(plot.HoverMeasure(hover) is { Distance: 0, Amount: > 0, Dollars: true },
                "The best quote has zero distance and contributes its own volume in the selected unit.");
            var clearLimit = Enumerable.Range(0, plot.VisibleRows)
                .Select(i => new Point(plot.TapeWidth - 4, top + (i + .5) * PlayerLadderPlot.RowHeight))
                .First(point => plot.LimitAt(point) != null);
            var hoverLimit = new Point(plot.ActualWidth - 8, clearLimit.Y);
            Check(plot.HoverMeasure(hoverLimit) is { Distance: > 0, Amount: > 0, Dollars: true },
                "A farther quote must report a cumulative distance and amount while a limit is active.");
            plot.Hover(hoverLimit);
            Capture("limit-and-hover.png");
            Check(ladders[0].TryCancelAt(clearLimit), "The cross on the pending row must cancel that order.");
            Check(plot.Mark is { Pending: false } && before.SequenceEqual(SHA256.HashData(File.ReadAllBytes(path))),
                "Canceling a simulated limit must not change the recorded file.");
            settings.PlayerPreferences.Defaults = settings.PlayerPreferences.Defaults with { ClosePositionShortcut = new(Key.F8, ModifierKeys.None) };
            panel.RefreshPreferences();
            plot.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(plot), 0, Key.F8)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Check(plot.Mark?.Position == null, "The configured shortcut must close the position in its ladder.");
            slider.Value = 0;
            await WaitFor(() => ladders.All(ladder => ladder.VisiblePrintCount == 0));
            var speed = Find<ComboBox>("Speed");
            speed.SelectedIndex = 4;
            Click("PlayButton");
            await WaitFor(() => slider.Value == slider.Maximum && ladders.All(ladder => ladder.VisiblePrintCount > 0));
            Capture("playback-end.png");
            VerifyGlobalSettings();
            await VerifyDenseBoard();
            Click("NewRecordingTab");
            Capture("selection.png");
        }
        finally { window.Close(); }

        T Find<T>(string name) where T : FrameworkElement => (T)panel.FindName(name);
        void VerifyGlobalSettings()
        {
            using var http = new HttpClient();
            using var bridge = new ColibriBridge(settings);
            int saves = 0;
            using var settingsPanel = new SettingsPanel(settings, new Updater(http), bridge, _ => { }, () => { }, () => { },
                openPlayer: true, savePlayer: () => { saves++; panel.RefreshPreferences(); });
            var dialog = new Window { Width = 712, Height = 661, Owner = window, Content = settingsPanel };
            dialog.Show();
            try
            {
                dialog.UpdateLayout();
                var price = Children<TextBox>(settingsPanel).Single(input =>
                    AutomationProperties.GetName(input) == "Шаг цены для старых записей");
                Check(price.IsVisible && Children<StackPanel>(settingsPanel).Any(group => AutomationProperties.GetName(group) == "Плеер"),
                    "The app's Player settings page must contain the common defaults.");
                price.Text = "0,01";
                price.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, price, settingsPanel)
                    { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
                Check(settings.PlayerPreferences.Defaults.PriceTick == .01m && saves == 1, "The common settings must save on commit.");
                settings.PlayerPreferences.Defaults = settings.PlayerPreferences.Defaults with { PriceTick = 0 };
                Children<Button>(settingsPanel).Single(button => AutomationProperties.GetName(button) == "Внешний вид стаканов")
                    .RaiseEvent(new(ButtonBase.ClickEvent));
                var font = Children<ComboBox>(settingsPanel).Single(input => AutomationProperties.GetName(input) == "Шрифт стакана");
                font.SelectedIndex = 1;
                var zoom = Children<TextBox>(settingsPanel).Single(input => AutomationProperties.GetName(input) == "Масштаб стаканов, %");
                zoom.Text = "75";
                zoom.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, zoom, settingsPanel)
                    { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
                var liveBooks = Children<PlayerLadder>(panel).ToArray();
                Check(font.SelectedValue is string family && liveBooks.Length == 3 && liveBooks.All(ladder =>
                    Children<PlayerLadderPlot>(ladder).Single() is { Options.BookScale: 75 } plot && plot.BookFont.Source == family &&
                    ladder.Children.OfType<DockPanel>().Single().LayoutTransform is ScaleTransform { ScaleX: .75, ScaleY: .75 } &&
                    Children<Button>(ladder).Single(button => AutomationProperties.GetName(button).StartsWith("Настройки стакана"))
                        .Content is System.Windows.Shapes.Path),
                    "Changing the global font and zoom updates every ladder and its vector settings button.");
                font.SelectedIndex = 0;
                zoom.Text = "85";
                zoom.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, zoom, settingsPanel)
                    { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
                CaptureElement(settingsPanel, "player-settings.png");
                Children<Button>(settingsPanel).Single(button => AutomationProperties.GetName(button) == "Учебная торговля")
                    .RaiseEvent(new(ButtonBase.ClickEvent));
                var preset = Children<TextBox>(settingsPanel).Single(input => AutomationProperties.GetName(input) == "Кнопка 1, $");
                Check(preset.IsVisible, "The working amounts must have their own settings page.");
                preset.Text = "12,50";
                preset.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, preset, settingsPanel)
                    { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
                Check(liveBooks.All(ladder => Children<PlayerLadderPlot>(ladder).Single().Options.WorkingVolumes(PlayerAmountUnit.Dollars)[0] == 12.5m),
                    "Editing a common button value must update all open ladders.");
            }
            finally { dialog.Close(); }
        }

        async Task VerifyDenseBoard()
        {
            var sources = Enumerable.Range(1, 21).Select(i => PlayerStreams.Describe(new Market(Venue.Binance, $"TEST{i}", "TEST", "USDT")
                { PriceTick = .01m })!).ToArray();
            var info = new PlayerRecordingInfo(Guid.NewGuid(), "TEST", DateTimeOffset.UtcNow, sources, 20);
            string path = library.NewPath(info.Id);
            var journal = sources.Select((_, i) => Book(PlayerEventKind.BookSnapshot, 1, [new(9.24m, 4), new(7, 5)],
                [new(9.25m, 2), new(9.49m, 3), new(9.50m, 7)]) with { At = i + 1, Market = i }).ToArray();
            using (var stream = File.Create(path))
            using (var writer = new BinaryWriter(stream))
            {
                PlayerArchive.WriteHeader(writer, info);
                long offset = stream.Position;
                PlayerArchive.WriteChunk(writer, new(new PlayerState(sources, projected: true).Frame(), journal));
                PlayerArchive.WriteIndex(writer, new(100, journal.Length, [new(1, offset)], [], null));
            }
            using (var file = new PlayerArchive(path)) await panel.Open(file.Entry);
            Find<Slider>("Timeline").Value = 100;
            window.Width = 920;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            var board = Find<Grid>("Ladders");
            var books = board.Children.OfType<PlayerLadder>().ToArray();
            Check(books.Length == 21 && books.All(book => book.ActualWidth > 0) &&
                Math.Abs(books.Sum(book => book.ActualWidth) + 60 - board.ActualWidth) < 2,
                $"All 21 ladders must fit inside the viewport. Board {board.ActualWidth}; columns {string.Join(", ", books.Select(book => book.ActualWidth))}.");
            await WaitFor(() => books.All(book => Children<PlayerLadderPlot>(book).Single().Center.HasValue));
            Capture("all-markets.png");

            var settingsForGrid = new PlayerLadderSettings(Group: 25, TradeMinimum: 1000, FullCell: 160);
            var plot = new PlayerLadderPlot(sources[0], .01m, settingsForGrid);
            var traceWindow = new Window { Width = 370, Height = 546, Owner = window, Content = plot };
            plot.ShowBook(new([new(9.24m, 4), new(7, 5)], [new(9.25m, 2), new(9.49m, 3), new(9.50m, 7)], null, null), settingsForGrid);
            traceWindow.Show();
            try
            {
                traceWindow.UpdateLayout();
                double top = Math.Floor((plot.ActualHeight - plot.VisibleRows * PlayerLadderPlot.RowHeight) / 2);
                var hits = Enumerable.Range(0, plot.VisibleRows).Select(i => plot.LevelAt(new Point(plot.ActualWidth - 8,
                    top + (i + .5) * PlayerLadderPlot.RowHeight))).OfType<PlayerLadderPlot.PriceHit>().ToArray();
                Check(hits.Single(hit => hit.Price == 9.25m).Volume is { Levels: 2, Coins: 5 } &&
                    hits.Single(hit => hit.Price == 8.50m).Volume.Levels == 0 &&
                    hits.Single(hit => hit.Price == 7.00m).Volume.Levels == 1,
                    "The visible ribbon must keep blank prices and add the real sizes in each bucket.");
                var mixedTrades = Enumerable.Range(1, 10).Reverse().Select(i => new PlayerTapeRow(0, i * 500_000L,
                    new(8.75m + (i % 5) * .25m, i is 2 or 9 ? 500 : 5, i,
                        i % 2 == 0 ? PlayerSide.Buy : PlayerSide.Sell, i.ToString()))).ToArray();
                plot.ShowTrades(mixedTrades, 5_000_000);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(plot.VisiblePrintCount == 2, "The continuous tape must also include the visible bubbles.");
                var bitmap = CaptureElement(plot, "continuous-tape.png");
                int stride = bitmap.PixelWidth * 4;
                var pixels = new byte[bitmap.PixelHeight * stride];
                bitmap.CopyPixels(pixels, stride, 0);
                int volumeRow = Enumerable.Range(0, plot.VisibleRows).Single(i =>
                    plot.LevelAt(new Point(plot.ActualWidth - 8, top + (i + .5) * PlayerLadderPlot.RowHeight))?.Price == 9.50m);
                int midY = (int)(top + (volumeRow + .5) * PlayerLadderPlot.RowHeight);
                int edge = (int)plot.TapeWidth;
                Check(pixels[midY * stride + (edge + 24) * 4 + 2] == 145 &&
                    pixels[midY * stride + (edge + 65) * 4 + 2] == 57,
                    "The partial volume bar must start at the left of the cell and fill to the right.");
                int volumeBottom = (int)(top + (volumeRow + 1) * PlayerLadderPlot.RowHeight - 1);
                Check(pixels[volumeBottom * stride + (edge + 24) * 4 + 2] == 145,
                    "The volume fill must extend to the bottom of the row without a separator gap.");
                int emptyRow = Enumerable.Range(0, plot.VisibleRows).Single(i =>
                    plot.LevelAt(new Point(plot.ActualWidth - 8, top + (i + .5) * PlayerLadderPlot.RowHeight))?.Price == 8.50m);
                int lastY = (int)(top + (emptyRow + 1) * PlayerLadderPlot.RowHeight - 1);
                Check(pixels[lastY * stride + (edge + 24) * 4 + 2] == 57,
                    "There is no separator drawn along the bottom of a plain price row.");
                bool[] trace = Enumerable.Range(0, (int)plot.ActualWidth / 3).Select(x => Enumerable.Range(0, bitmap.PixelHeight)
                    .Any(y => pixels[y * stride + x * 4 + 2] > 45)).ToArray();
                Check(trace.Skip(45).Take(45).All(value => value), "Filtered trades must paint a connected trace across the tape.");

                plot.ShowTrades([], 0);
                var quoteSettings = settingsForGrid with { PriceDecimals = 1, FullCell = 90_000, VolumeOne = 0, VolumeTwo = 0 };
                var separated = new PlayerBookView([new(9.24m, 4), new(7, 5)],
                    [new(9.25m, 3), new(9.50m, 1234)], null, null);
                var merged = separated with { Bids = [new(9.26m, 4), new(7, 5)], Asks = [new(9.27m, 3), new(9.50m, 1234)] };
                plot.ShowBook(separated, quoteSettings);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                AssertGlyphs();
                plot.ShowBook(merged, quoteSettings);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                AssertDistinctQuotes();
                AssertGlyphs();
                CaptureElement(plot, "spread-full-rows.png");

                var percentSettings = quoteSettings with { Aggregation = PlayerAggregation.Percent, Percent = 10m };
                plot.ShowBook(separated, percentSettings);
                plot.Pan(1);
                plot.ShowBook(merged, percentSettings);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                AssertDistinctQuotes();

                var pennyMarket = sources[0] with
                {
                    Market = new Market(Venue.KuCoin, "10000REKTUSDTM", "10000REKT", "USDT", new("contract", 1000))
                        { PriceTick = .0000001m }
                };
                var pennyOptions = settingsForGrid with { PriceDecimals = 0, Dollars = true };
                var penny = new PlayerLadderPlot(pennyMarket, null, pennyOptions);
                var pennyBook = new PlayerBookView([new(.0005881m, 25)], [new(.0005900m, 50)], null, null);
                traceWindow.Content = penny;
                penny.ShowBook(pennyBook with { Asks = [] }, pennyOptions);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(Glyphs(VisualTreeHelper.GetDrawing(penny)).Any(glyph => HasText(glyph, "0.0005881")),
                    "A one-sided KuCoin snapshot must retain its visible fractional price.");
                penny.ShowBook(pennyBook, pennyOptions);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var pennyGlyphs = Glyphs(VisualTreeHelper.GetDrawing(penny)).ToArray();
                Check(pennyGlyphs.Any(glyph => HasText(glyph, "0.0005881")) && pennyGlyphs.Any(glyph => HasText(glyph, "0.0005900")) &&
                    pennyGlyphs.Any(glyph => HasText(glyph, "15")),
                    "KuCoin prices remain exact at 25× while the resting dollar amount is rounded.");
                CaptureElement(penny, "penny-quote-prices.png");

                var evaaMarket = sources[0] with
                {
                    Market = new Market(Venue.Binance, "EVAAUSDT", "EVAA", "USDT", new("usdm")) { PriceTick = .0001m }
                };
                var evaaOptions = quoteSettings with { Group = 100, PriceDecimals = 4 };
                var evaa = new PlayerLadderPlot(evaaMarket, null, evaaOptions);
                var wideSpread = new PlayerBookView([new(4.4599m, 451), new(4.38m, 93)],
                    [new(4.4601m, 672), new(4.53m, 800)], null, null);
                var sharedStep = wideSpread with
                {
                    Bids = [new(4.4646m, 451), wideSpread.Bids[1]], Asks = [new(4.4670m, 672), wideSpread.Asks[1]]
                };
                traceWindow.Content = evaa;
                traceWindow.UpdateLayout();
                evaa.ShowBook(wideSpread, evaaOptions);
                int upperRow = EvaaRow(4.53m), lowerRow = EvaaRow(4.38m);
                for (int i = 0; i < 8; i++)
                {
                    evaa.ShowBook(sharedStep, evaaOptions);
                    Check(EvaaRow(4.53m) == upperRow && EvaaRow(4.38m) == lowerRow &&
                        EvaaRow(4.4646m) == EvaaRow(4.4670m) + 1,
                        "A Binance EVAA 100× bucket collision must preserve surrounding rows and exact best prices.");
                    evaa.ShowBook(wideSpread, evaaOptions);
                    Check(EvaaRow(4.53m) == upperRow && EvaaRow(4.38m) == lowerRow,
                        "Separating the EVAA quotes again must not shift the ladder.");
                }

                int EvaaRow(decimal price)
                {
                    double firstRow = Math.Floor((evaa.ActualHeight - evaa.VisibleRows * PlayerLadderPlot.RowHeight) / 2);
                    return Enumerable.Range(0, evaa.VisibleRows).Single(i => evaa.LevelAt(new Point(evaa.ActualWidth - 8,
                        firstRow + (i + .5) * PlayerLadderPlot.RowHeight))?.Price == price);
                }

                void AssertDistinctQuotes()
                {
                    var displayed = Enumerable.Range(0, plot.VisibleRows).Select(i => plot.LevelAt(new Point(plot.ActualWidth - 8,
                        top + (i + .5) * PlayerLadderPlot.RowHeight))).ToArray();
                    int sellQuote = Array.FindIndex(displayed, hit => hit is { Price: 9.27m, Side: BookSide.Ask, Volume.Coins: 3 });
                    int buyQuote = Array.FindIndex(displayed, hit => hit is { Price: 9.26m, Side: BookSide.Bid, Volume.Coins: 4 });
                    Check(sellQuote >= 0 && buyQuote == sellQuote + 1,
                        "A shared bucket must show the exact best ask and bid on separate full rows.");
                    var glyphs = Glyphs(VisualTreeHelper.GetDrawing(plot)).ToArray();
                    Check(glyphs.Any(glyph => HasText(glyph, "9.27")) && glyphs.Any(glyph => HasText(glyph, "9.26")),
                        "The spread quotes must keep enough precision to be distinct even with rounded grid labels.");
                    var prices = glyphs.Select(glyph => new string(glyph.GlyphRun.Characters?.ToArray() ?? []))
                        .Where(text => text.Contains('.') && text.All(character => char.IsAsciiDigit(character) || character == '.'));
                    Check(prices.All(text => text.Length - text.IndexOf('.') - 1 == 2),
                        "Grid and spread prices must all have the same two visible decimal places.");
                }

                void AssertGlyphs()
                {
                    var glyphs = Glyphs(VisualTreeHelper.GetDrawing(plot)).ToArray();
                    Check(glyphs.Length > 0 && glyphs.All(glyph => glyph.GlyphRun.FontRenderingEmSize == 11),
                        "Every book price and volume uses the same font size as quotes move across buckets.");
                    Check(glyphs.All(glyph => glyph.ForegroundBrush is SolidColorBrush brush && brush.Color == Colors.White),
                        "Price and volume labels use one color even in filled cells and across the spread.");
                    var volumeLabels = glyphs.Where(glyph => HasText(glyph, "1.2K")).ToArray();
                    Check(volumeLabels is [{ ForegroundBrush: SolidColorBrush brush }] && brush.Color == Colors.White,
                        "A partially filled bar must draw its volume label once in a single color.");
                }

                static bool HasText(GlyphRunDrawing glyph, string expected) =>
                    glyph.GlyphRun.Characters?.SequenceEqual(expected) == true;

                static IEnumerable<GlyphRunDrawing> Glyphs(Drawing? drawing)
                {
                    if (drawing is GlyphRunDrawing glyph) yield return glyph;
                    if (drawing is DrawingGroup group)
                        foreach (var child in group.Children)
                            foreach (var result in Glyphs(child)) yield return result;
                }
            }
            finally { traceWindow.Close(); }
        }
        static IEnumerable<T> Children<T>(DependencyObject root) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T match) yield return match;
                foreach (var descendant in Children<T>(child)) yield return descendant;
            }
        }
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
            window.UpdateLayout();
            CaptureElement(panel, name);
        }
        RenderTargetBitmap CaptureElement(FrameworkElement element, string name)
        {
            Directory.CreateDirectory(output);
            var bitmap = new RenderTargetBitmap((int)element.ActualWidth, (int)element.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(element);
            var image = new PngBitmapEncoder();
            image.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(output, name));
            image.Save(file);
            return bitmap;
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
