using System.Windows;
using System.Windows.Media;

namespace ThinMarketMonitor;

internal sealed partial class CandlePlot
{
    internal bool Replaying { get; set; }
    internal long? ReplayCursor { get; private set; }
    internal bool IsReplayPlayback { get; private set; }
    internal bool IsSeeking => drag?.Mode == Operation.Replay;
    internal event Action<long>? ReplayMoved;
    internal event Action? SeekEnded;

    internal sealed record LiveView(int Frame, Candle[] Candles, double Visible, double? End, (double Low, double High)? Price);

    internal LiveView CaptureLiveView() => new(Frame, candles, visible, manualEnd, fixedPrice);

    internal void RestoreLiveView(LiveView? saved)
    {
        CancelGesture();
        manualEnd = null;
        fixedPrice = null;
        if (saved?.Frame == Frame && saved.Candles.Length > 0)
        {
            visible = saved.Visible;
            manualEnd = saved.End;
            fixedPrice = saved.Price;
            Set(saved.Candles);
        }
        InvalidateVisual();
    }

    internal long DefaultReplayTime(long now)
    {
        if (CurrentView() is not { } view) return now - 30 * BarTime;
        long center = (long)view.Time(view.Plot.Left + view.Plot.Width * .65);
        return Math.Clamp(center, candles[0].Time, candles[^1].Time);
    }

    internal void SetReplayCursor(long? value, bool playback = false)
    {
        if (playback && !IsReplayPlayback && ReplayCursor.HasValue && candles.Length > 0)
            manualEnd ??= LiveEnd(visible);
        if (playback && !IsSeeking && manualEnd is double right && ReplayCursor is long previous &&
            value is long current && current > previous && previous <= right)
        {
            double margin = visible * BarTime * .04;
            if (current > right - margin) manualEnd = current + margin;
        }
        ReplayCursor = value;
        IsReplayPlayback = playback;
        InvalidateVisual();
    }

    private static double CursorX(View view, long time) =>
        Math.Clamp(view.X(time), view.Plot.Left + 2, view.Plot.Right - 2);

    private bool OnReplayCursor(Point at, View view) =>
        ReplayCursor is long time && view.ContainsPricePlot(at) &&
        Math.Abs((IsReplayPlayback ? CursorX(view, time) : view.X(time)) - at.X) <= 7;

    private void MoveReplayCursor(View view, Point point)
    {
        if (candles.Length == 0) return;
        long time = (long)view.Time(view.Bound(point).X);
        if (IsReplayPlayback)
        {
            // Keep the time axis stationary under the pointer as the visible prefix changes.
            manualEnd = view.End;
            if (time <= candles[0].Time + 12 * BarTime) OlderRequested?.Invoke();
            ReplayMoved?.Invoke(time);
        }
        else ReplayMoved?.Invoke(Math.Clamp(time, candles[0].Time, candles[^1].Time + BarTime - 1));
    }

    private void EndPlotDrag()
    {
        bool seeking = IsSeeking && IsReplayPlayback;
        drag = null;
        if (seeking) SeekEnded?.Invoke();
    }

    private void DrawReplayCursor(DrawingContext dc, View view)
    {
        if (ReplayCursor is not long time) return;
        var bounds = view.Plot;
        double x = view.X(time);
        if (IsReplayPlayback)
        {
            x = CursorX(view, time);
            dc.PushOpacity(IsSeeking ? .95 : .53);
            dc.DrawLine(new Pen(accent, 1), new Point(x, bounds.Top), new Point(x, bounds.Bottom));
            dc.DrawRoundedRectangle(accent, null, new Rect(x - 3, bounds.Top, 6, 10), 2, 2);
            dc.Pop();
            return;
        }
        if (x > bounds.Right) return;
        double left = Math.Max(x, bounds.Left);
        dc.PushOpacity(.72);
        dc.DrawRectangle(background, null, new Rect(left, bounds.Top, bounds.Right - left, bounds.Height));
        dc.Pop();
        if (x < bounds.Left) return;
        dc.DrawLine(new Pen(accent, 1.5), new Point(x, bounds.Top), new Point(x, bounds.Bottom));
        var caption = Text(DateTimeOffset.FromUnixTimeMilliseconds(time).ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", Russian), onAccent);
        FitAxisLabel(caption, bounds.Width - 8);
        double width = Math.Min(caption.Width + 8, bounds.Width);
        double labelX = Math.Clamp(x - width / 2, bounds.Left, Math.Max(bounds.Left, bounds.Right - width));
        dc.DrawRoundedRectangle(accent, null, new Rect(labelX, bounds.Top, width, caption.Height + 4), 3, 3);
        dc.DrawText(caption, new Point(labelX + 4, bounds.Top + 2));
    }
}
