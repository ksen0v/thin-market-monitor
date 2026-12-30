using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace ThinMarketMonitor;

internal sealed partial class ChartCell
{
    private readonly ReplayControls? replay;

    private sealed class ReplayControls
    {
        private const string Format = "dd.MM.yyyy HH:mm:ss";
        private readonly ChartCell cell;
        private readonly CandlePlot plot;
        private readonly WrapPanel bar = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(5, 0, 5, 2) };
        private readonly TextBox date = new() { Width = 153, MinHeight = 23, ToolTip = "Местное время · ДД.ММ.ГГГГ ЧЧ:ММ:СС" };
        private readonly Button jump = Command("Перейти");
        private readonly Button play = Terminal.IconButton("play", "Старт");
        private readonly DispatcherTimer clock = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(50) };
        private readonly Button speed = Command("1×");
        internal Button Toggle { get; } = Terminal.IconButton("player-nav", "Replay · выбрать начало воспроизведения");
        private ReplayHistory? history;
        private long position, end, lastTick, lastSeek;
        private int rate = 1;
        private bool selecting, preparing, running, retry;
        private long? seekTarget;
        internal CandlePlot.LiveView? LiveView { get; private set; }

        internal ReplayControls(ChartCell cell, Panel actions)
        {
            this.cell = cell;
            plot = cell.plot;
            clock.Tick += (_, _) => Advance();
            plot.SeekEnded += () =>
            {
                seekTarget = null;
                lastTick = Environment.TickCount64;
            };
            actions.Children.Add(Toggle);
            Toggle.Click += (_, _) =>
            {
                if (plot.Replaying) { cell.ResetFeed(switchMode: true); return; }
                end = cell.api.CandleNow;
                LiveView = plot.CaptureLiveView();
                Toggle.Foreground = Terminal.Brush("Accent");
                plot.Replaying = true;
                bar.Visibility = Visibility.Visible;
                Select(plot.DefaultReplayTime(end), switchMode: true);
            };
            plot.ReplayMoved += time =>
            {
                if (!plot.Replaying || history == null) return;
                bool wasAtEnd = position == end;
                if (!selecting && plot.IsSeeking) seekTarget = time;
                SetPosition(selecting ? time : history.Seek(time));
                if (selecting) plot.SetReplayCursor(position);
                else Render();
                if (wasAtEnd && position < end) cell.SetChartDetail(history.Limit ?? "");
                play.IsEnabled = position < end || running || preparing;
            };
            AutomationProperties.SetName(date, "Дата и время Replay");
            date.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                Jump();
                e.Handled = true;
            };
            jump.Click += (_, _) => Jump();
            play.Click += (_, _) => Play();
            speed.ToolTip = "Скорость воспроизведения";
            Terminal.AttachMenu(speed, new[] { 1, 2, 5, 10, 30, 60, 300, 3600 }.Select(value =>
            {
                var item = new MenuItem { Header = $"{value}×" };
                item.Click += (_, _) => { Advance(); rate = value; speed.Content = item.Header; };
                return item;
            }), 74);
            var exit = Command("В live");
            exit.Click += (_, _) => cell.ResetFeed(switchMode: true);
            foreach (var control in new Control[] { date, jump, play, speed, exit }) bar.Children.Add(control);
            DockPanel.SetDock(bar, Dock.Top);
            cell.layout.Children.Add(bar);
        }

        private static Button Command(string text) => new()
        {
            Content = text, Style = Terminal.Style("IconButton"), MinHeight = 23, Padding = new Thickness(6, 1, 6, 1)
        };

        internal void Close()
        {
            if (!plot.Replaying) return;
            clock.Stop();
            preparing = running = selecting = plot.Replaying = false;
            history = null;
            LiveView = null;
            seekTarget = null;
            plot.SetReplayCursor(null);
            Toggle.Foreground = Terminal.Brush("Text");
            bar.Visibility = Visibility.Collapsed;
        }

        private void Select(long time, bool switchMode = false)
        {
            selecting = true;
            preparing = running = false;
            SetPosition(time);
            cell.ResetFeed(keepReplay: true, switchMode: switchMode);
        }

        private void SetPosition(long time)
        {
            lastSeek = Environment.TickCount64;
            position = Math.Clamp(time, 0, end) / 1000 * 1000;
            UpdateDate();
        }

        private void UpdateDate() => date.Text = DateTimeOffset.FromUnixTimeMilliseconds(position)
            .ToLocalTime().ToString(Format, CultureInfo.InvariantCulture);

        private bool TryDate(out long time)
        {
            time = 0;
            if (DateTime.TryParseExact(date.Text.Trim(), [Format, "dd.MM.yyyy HH:mm"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var value) && !TimeZoneInfo.Local.IsInvalidTime(value))
            {
                time = new DateTimeOffset(value).ToUnixTimeMilliseconds();
                if (time >= 0 && time <= end) return true;
            }
            cell.SetChartDetail("Введите местное время до начала сеанса · ДД.ММ.ГГГГ ЧЧ:ММ:СС");
            return false;
        }

        private void Jump()
        {
            if (TryDate(out long time)) Select(time);
        }

        private void Play()
        {
            if (retry) { cell.ResetFeed(keepReplay: true); return; }
            if (history == null && !running && !preparing) return;
            if (selecting)
            {
                if (!TryDate(out long time)) return;
                if (time != position) { Select(time); return; }
                selecting = false;
                Render();
            }
            if (running || preparing)
            {
                Advance();
                preparing = running = false;
                clock.Stop();
                if (position < end) cell.SetChartDetail(history?.Limit ?? "");
            }
            else
            {
                preparing = true;
                cell.SetChartDetail("Загрузка запаса для Replay…");
            }
            UpdateCommands();
        }

        private void Advance()
        {
            if (!running || plot.IsSeeking) return;
            long now = Environment.TickCount64;
            long previous = position;
            position = Math.Min(end, position + (now - lastTick) * rate);
            lastTick = now;
            if (position / 1000 != previous / 1000 || position == end) Render();
            if (position < end) return;
            running = false;
            clock.Stop();
            cell.SetChartDetail("Конец истории · перемотайте назад или вернитесь в live");
            UpdateCommands();
        }

        private void Render()
        {
            if (selecting) return;
            // The timestamp, marker and visible OHLCV always describe the same instant.
            UpdateDate();
            if (history == null) return;
            long shown = position / 1000 * 1000;
            plot.SetReplayCursor(shown, playback: true);
            plot.Set(history.Visible(shown));
        }

        private void UpdateCommands()
        {
            date.IsReadOnly = !selecting;
            jump.Visibility = selecting ? Visibility.Visible : Visibility.Collapsed;
            string action = retry ? "Повторить" : selecting ? "Старт" : running || preparing ? "Пауза" : "Продолжить";
            play.Content = retry ? action : Terminal.Icon(running || preparing ? "pause" : "play");
            play.ToolTip = action;
            AutomationProperties.SetName(play, action);
            AutomationProperties.SetItemStatus(play, preparing ? "Загрузка" : running ? "Воспроизведение" : "");
            play.Foreground = Terminal.Brush("Accent");
            play.IsEnabled = retry || running || preparing || history != null && position < end;
        }

        internal async Task Run(Market instrument, int tf, CancellationTokenSource source, Candle[]? snapshot)
        {
            var ct = source.Token;
            var data = new ReplayHistory(cell.api, instrument, tf, end);
            history = null;
            seekTarget = null;
            retry = false;
            UpdateCommands();
            plot.SetReplayCursor(selecting ? position : null);
            try
            {
                if (snapshot is { Length: > 1 }) data.UseSnapshot(snapshot);
                else
                {
                    cell.SetChartDetail("Загрузка истории…");
                    await data.Load(position, ct);
                }
                ct.ThrowIfCancellationRequested();
                if (data.Preview.Length == 0 || data.Preview[0].Time > data.Start(position))
                {
                    preparing = running = false;
                    UpdateCommands();
                    cell.SetChartDetail("Нет истории на эту дату" + (data.Limit == null ? "" : $" · {data.Limit}"));
                    if (!selecting) jump.Visibility = Visibility.Visible;
                    date.IsReadOnly = false;
                    return;
                }
                history = data;
                UpdateCommands();
                cell.SetChartDetail(data.Limit ?? "");
                if (selecting) plot.Set(data.Preview);
                else Render();
                // This worker only replenishes history. Neither network I/O nor backoff drives the clock.
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (cell.olderRequested)
                        {
                            cell.olderRequested = false;
                            bool found = data.CanPrepend && await data.Prepend(ct);
                            ct.ThrowIfCancellationRequested();
                            cell.SetChartDetail(found ? data.Limit ?? "" : data.Limit ?? "Граница загруженной истории");
                            if (selecting) plot.Set(data.Preview);
                            else
                            {
                                // The pointer may be stationary beyond the old left boundary.
                                if (found && seekTarget is long target)
                                {
                                    SetPosition(data.Seek(target));
                                    cell.olderRequested = position > target && data.CanPrepend;
                                }
                                Render();
                                if (cell.olderRequested) continue;
                            }
                        }
                        // Only the clock waits for mouse-up. Keep extending the visible prefix
                        // while dragging, always rendering the most recent pointer position.
                        if (!selecting || !plot.IsSeeking && Environment.TickCount64 - lastSeek >= 350)
                        {
                            bool filled = await data.Prepare(position, rate, ct, plot.IsSeeking);
                            ct.ThrowIfCancellationRequested();
                            if (filled) Render();
                            else if (preparing && !plot.IsSeeking)
                            {
                                preparing = false;
                                running = true;
                                lastTick = Environment.TickCount64;
                                clock.Start();
                                UpdateCommands();
                                cell.SetChartDetail(data.Limit ?? "");
                            }
                            if (filled) continue;
                        }
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && ChartFeatures.ExpectedNetworkError(ex))
                    {
                        cell.SetChartDetail("Задержка истории · повторяем запрос", ExchangeApi.ConnectionProblem(ex));
                        await Task.Delay(2000, ct);
                    }
                    await Task.Delay(plot.IsSeeking ? 32 : 100, ct);
                }
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (Exception ex) when (ChartFeatures.ExpectedNetworkError(ex))
            {
                retry = true;
                preparing = running = false;
                UpdateCommands();
                cell.SetChartDetail("История не загрузилась · повторите запрос", ExchangeApi.ConnectionProblem(ex));
            }
            finally
            {
                if (ReferenceEquals(cell.refresh, source))
                {
                    if (!running) clock.Stop();
                    cell.refresh = null;
                }
                source.Dispose();
            }
        }
    }
}
