using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using ThinMarketMonitor;

internal static partial class ReplayChecks
{
    internal static async Task Ui()
    {
        using var handler = new HistoryHandler { Continuous = true };
        using var http = new HttpClient(handler);
        var api = new ExchangeApi(http, new Clock());
        var features = new ChartFeatures(new Settings(), api, _ => null, () => { });
        ChartCell Panel() => new(api, 0, null, () => { }, () => 1, () => new(Key.R), () => [1, 60],
            features, compact: true, allowReplay: true) { Height = 280 };
        var first = Panel();
        var second = Panel();
        var window = new Window { Content = new StackPanel { Children = { first, second } }, Width = 850, Height = 625 };
        int observed = 0;
        first.TradeObserved += (_, _, _) => observed++;
        first.OpenInColibri += _ => observed++;
        first.PriceAlertRequested += (_, _, _) => observed++;
        try
        {
            window.Show();
            first.SetFrame(1);
            first.Assign(Linear, false);
            first.Activate(true);
            await Until(() => Bars(first).Length >= 30);
            Check(first.Plot.VolumeBrush(new(0, 10, 12, 9, 12, 2, true)) == Terminal.Brush("VolumeUp") &&
                first.Plot.VolumeBrush(new(0, 10, 12, 9, 9, 2, true)) == Terminal.Brush("VolumeDown"),
                "observed Binance second volume uses the current direction immediately");
            Check(Bars(first)[0].Time < api.CandleNow - 10000, "cold Binance 1s chart contains history");
            first.SetFrame(60);
            second.Assign(Inverse, false);
            second.Activate(true);
            await Until(() => Bars(first).Length > 0 && Bars(second).Length > 0);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var zoom = typeof(CandlePlot).GetField("visible", flags)!;
            var drawings = typeof(CandlePlot).GetField("drawings", flags)!;
            var level = new ChartDrawing(Guid.NewGuid(), DrawingKind.HorizontalLine, new(Open, 10.5), default);
            features.SetDrawings(Linear.Key, [level]);
            var lineTool = Button(first, "Горизонтальная линия в обе стороны");
            if (!lineTool.IsVisible) Click(Button(first, "Панель рисования"));
            Check(lineTool.IsVisible && lineTool.IsEnabled, "drawing toolbar is open before replay");
            zoom.SetValue(first.Plot, 250d);
            var live = Bars(first);
            Click(Replay(first));
            Check(ReferenceEquals(live, Bars(first)) && Equals(zoom.GetValue(first.Plot), 250d) &&
                ((ChartDrawing[])drawings.GetValue(first.Plot)!).Single() == level,
                "entering selection keeps the live candles, scale and manual levels synchronously");
            Check(lineTool.IsVisible && lineTool.IsEnabled, "drawing toolbar stays open in replay");
            Click(lineTool);
            Check(first.Plot.CurrentDrawingTool == DrawingKind.HorizontalLine, "drawing tools work in replay");
            Click(lineTool);
            Click(Replay(second));
            await Until(() => Bars(first).Length > 0 && Bars(second).Length > 0);
            window.UpdateLayout();
            Check(first.Plot.ReplayCursor is long cursor && Bars(first)[0].Time < cursor &&
                cursor < Bars(first)[^1].Time, "selection line inside chart with candles on both sides");
            var date = Children(first).OfType<TextBox>().Single();
            date.Text = DateTimeOffset.FromUnixTimeMilliseconds(Open + 12200).ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss");
            Click(Button(first, "Перейти"));
            await Until(() => Bars(first).Length > 0);
            Check(Button(first, "Старт").Content is Viewbox, "icon for start");
            Click(Button(first, "Старт"));
            var last = Bars(first)[^1];
            Check(first.Plot.IsReplayPlayback && first.Plot.ReplayCursor == Open + 12000 &&
                (last.Time < Open || last is { Time: Open, Close: 8, QuoteVolume: 192 }) &&
                Button(first, "Пауза").Content is Viewbox, "start hides preview immediately and keeps playback marker");
            Click(Button(first, "Пауза"));
            Check(((ChartDrawing[])drawings.GetValue(first.Plot)!).Single() == level && lineTool.IsEnabled,
                "playback keeps the original drawing");
            await Until(() => Bars(first)[^1].Time == Open);
            Check(Bars(first)[^1] is { Close: 8, QuoteVolume: 192 } && first.Plot.LastTradedPrice == 8,
                "partial minute uses only twelve completed seconds");
            string paused = date.Text;
            first.SetFrame(1);
            await Until(() => Bars(first).Length > 0);
            Check(date.Text == paused && Bars(first)[^1].Time == Open + 11000 && first.Instrument == Linear,
                "paused minute to second keeps instrument and instant");
            foreach (int tf in new[] { 5, 15 })
            {
                first.SetFrame(tf);
                long start = ExchangeApi.CandleStart(Open + 12000, tf * 1000);
                await Until(() => Bars(first).Length > 0 && Bars(first)[^1].Time == start);
                Check(date.Text == paused && Bars(first)[^1].QuoteVolume == (Open + 12000 - start) / 1000 * 16,
                    "5s/15s partial volume uses only closed seconds at the paused instant");
            }
            first.SetFrame(60);
            await Until(() => Bars(first).Length > 0 && Bars(first)[^1].Time == Open);
            Check(date.Text == paused && Bars(first)[^1].QuoteVolume == 192, "round trip preserves partial volume");
            Seek(first, Open - 60000);
            Check(Bars(first)[^1].Time == Open - 120000, "rewinding removes completed and partial candles immediately");
            Seek(first, Open + 12000);
            Check(Bars(first)[^1].QuoteVolume == 192 && date.Text == paused, "dragging forward restores partial candle and clock");
            var speed = Button(first, "1×");
            speed.ContextMenu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "10×"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Click(Button(first, "Продолжить"));
            await Until(() => date.Text != paused);
            Click(Button(first, "Пауза"));
            paused = date.Text;
            await Task.Delay(350);
            Check(date.Text == paused && second.Plot.ReplayCursor != null && observed == 0,
                "paused replay and independent selecting chart have no live side effects");
            var otherDate = Children(second).OfType<TextBox>().Single();
            otherDate.Text = DateTimeOffset.FromUnixTimeMilliseconds(Open + 58000).ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss");
            Click(Button(second, "Перейти"));
            await Until(() => Bars(second).Length > 0);
            handler.DelayRefill = true;
            Click(Button(second, "Старт"));
            await Until(() => AutomationProperties.GetItemStatus(Button(second, "Пауза")) == "Воспроизведение");
            Check(handler.BufferedThrough >= Open + 240000 && second.Plot.ReplayCursor == Open + 58000,
                "three minutes of seconds ready before clock starts, future is still hidden");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await handler.Refill.Task.WaitAsync(TimeSpan.FromSeconds(6));
            await Until(() => second.Plot.ReplayCursor >= Open + 62000);
            long cursorTime = second.Plot.ReplayCursor!.Value;
            double perSecond = Inverse.Turnover(2, 8);
            Check(Math.Abs(cursorTime - Open - 58000 - watch.ElapsedMilliseconds) < 300 &&
                Bars(second)[^1].Time == Open + 60000 && Bars(second)[^1].QuoteVolume == (cursorTime - Open - 60000) / 1000 * perSecond &&
                otherDate.Text == DateTimeOffset.FromUnixTimeMilliseconds(cursorTime).ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss"),
                $"1x clock/volume across a blocked request: {watch.ElapsedMilliseconds}ms, {cursorTime - Open}, {Bars(second)[^1]}");
            Click(Button(second, "Пауза"));
            handler.Release.TrySetResult();
            await Task.Delay(250);
            Check(second.Plot.ReplayCursor == cursorTime, "a late page cannot advance a paused chart");
            handler.Fail = true;
            first.SetFrame(300);
            await Until(() => Children(first).OfType<Button>().Any(b => Equals(b.Content, "Повторить")));
            Check(Bars(first).Length == 0, "failed history does not fall back to live");
            handler.Fail = false;
            Click(Button(first, "Повторить"));
            await Until(() => Bars(first).Length > 0);
            first.SetFrame(1);
            await Until(() => Bars(first).Length > 0);
            Click(Button(first, "В live"));
            Check(Bars(first).Length > 0, "return to live has no blank frame");
            await Until(() => Bars(first).Length > 0 && Bars(first)[^1].Time == api.CandleNow);
            Check(!first.Plot.Replaying && Bars(first)[^1].Time == api.CandleNow && second.Plot.Replaying,
                "exit reloads the current chart only");
            first.SetFrame(60);
            await Until(() => Bars(first).Length > 0);
            zoom.SetValue(first.Plot, 320d);
            live = Bars(first);
            Click(Replay(first));
            long anchor = Open - 240 * 60000L;
            date.Text = DateTimeOffset.FromUnixTimeMilliseconds(anchor).ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss");
            Click(Button(first, "Перейти"));
            await Until(() => Bars(first).Length > 0);
            Check(Bars(first)[^1].Time < anchor + 150 * 60000L, "target beyond the initial preview");
            Click(Button(first, "Старт"));
            Click(Button(first, "Пауза"));
            zoom.SetValue(first.Plot, 900d);
            typeof(CandlePlot).GetField("manualEnd", flags)!.SetValue(first.Plot, null);
            await HoldCursor(first.Plot, anchor);
            Click(Button(first, "В live"));
            Check(Bars(first).SequenceEqual(live) && Equals(zoom.GetValue(first.Plot), 320d) && lineTool.IsVisible &&
                ((ChartDrawing[])drawings.GetValue(first.Plot)!).Single() == level, "restore live viewport and drawings on exit");
            second.Assign(Linear, false);
            Check(!second.Plot.Replaying, "market change cancels replay");
            Console.WriteLine("WPF replay selection, held scrubbing, drawings, pause, speed, frame switches, retry, independent charts and live exit passed.");

            async Task HoldCursor(CandlePlot plot, long start)
            {
                // Use the real drag state without capturing the desktop pointer on a CI runner.
                var view = typeof(CandlePlot).GetMethod("CurrentView", flags)!.Invoke(plot, null)!;
                Point At(long stamp) => new((double)view.GetType().GetMethod("X")!.Invoke(view, [(double)stamp])!, 50);
                var mode = Enum.Parse(typeof(CandlePlot).GetNestedType("Operation", flags)!, "Replay");
                var drag = typeof(CandlePlot).GetNestedType("Drag", flags)!.GetConstructors().Single()
                    .Invoke([mode, At(start), view, 900d, MouseButton.Left, null]);
                typeof(CandlePlot).GetField("drag", flags)!.SetValue(plot, drag);
                try
                {
                    foreach (int delta in new[] { 150, -460 })
                    {
                        long minute = start + delta * 60000L;
                        typeof(CandlePlot).GetMethod("MoveGesture", flags)!.Invoke(plot, [drag, At(minute + 12100)]);
                        await Until(() => Bars(first).Length > 0 && Bars(first)[^1].Time == minute && Bars(first)[^1].QuoteVolume == 192);
                        Check(plot.IsSeeking && plot.ReplayCursor == minute + 12000 && Button(first, "Продолжить").IsEnabled,
                            "held cursor repaints through the twelfth second without mouse-up or a second movement");
                    }
                }
                finally { plot.CancelGesture(); }
            }
        }
        finally
        {
            first.Activate(false);
            second.Activate(false);
            window.Close();
        }

        static IEnumerable<DependencyObject> Children(ChartCell cell) => OverviewPresentationChecks.Descendants(cell);
        static void Seek(ChartCell cell, long time)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var view = typeof(CandlePlot).GetMethod("CurrentView", flags)!.Invoke(cell.Plot, null)!;
            Point At(long stamp) => new((double)view.GetType().GetMethod("X")!.Invoke(view, [(double)stamp])!, 50);
            Check(cell.Plot.ScaleCursor(At(cell.Plot.ReplayCursor!.Value)) == Cursors.SizeWE, "playback cursor is draggable");
            typeof(CandlePlot).GetMethod("MoveReplayCursor", flags)!.Invoke(cell.Plot, [view, At(time + 100)]);
        }
        static Button Replay(ChartCell cell) => Children(cell).OfType<Button>()
            .Single(b => AutomationProperties.GetName(b).StartsWith("Replay"));
        static Button Button(ChartCell cell, string title) => Children(cell).OfType<Button>().Single(b =>
            Equals(b.Content, title) || AutomationProperties.GetName(b) == title);
        static Candle[] Bars(ChartCell cell) => (Candle[])typeof(CandlePlot)
            .GetField("candles", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cell.Plot)!;
        static void Click(Button b)
        {
            Check(b.IsEnabled, "replay action enabled");
            b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        }
        static async Task Until(Func<bool> ready)
        {
            long deadline = Environment.TickCount64 + 10000;
            while (!ready())
            {
                if (Environment.TickCount64 >= deadline) throw new TimeoutException("Replay UI");
                await Task.Delay(30);
            }
        }
    }
}
