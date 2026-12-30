using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace ThinMarketMonitor;

internal sealed partial class CandlePlot
{
    private readonly Pen alertLine = new(Terminal.Brush("Accent"), 1) { DashStyle = new DashStyle([5d, 3d], 0) };
    private readonly Pen selectedAlertLine = new(Terminal.Brush("Text"), 1.5) { DashStyle = new DashStyle([5d, 3d], 0) };
    private readonly Brush drawingBadge = Terminal.Brush("Control");
    private readonly Brush warningBadge = Terminal.Brush("AccentSurface");
    private readonly Brush levelText = Terminal.Brush("Text");
    private PriceAlert[] priceAlertLevels = [];
    private Guid? selectedPriceAlert;
    private double? priceAlertPreview;
    private List<PriceLevelBadge>? priceLevelBadges;

    private readonly record struct PriceLevel(double Price, double Y, bool Selected, bool IsAlert = false);
    private readonly record struct PriceLevelBadge(PriceLevel Level, Rect Bounds);

    internal event Action<Guid, double>? PriceAlertMoved;
    internal event Action<Guid>? PriceAlertRemoved;

    internal void SetPriceAlertLevels(PriceAlert[] levels)
    {
        if (Replaying) levels = [];
        if (priceAlertLevels.AsSpan().SequenceEqual(levels)) return;
        var previous = SelectedAlert();
        priceAlertLevels = levels;
        var selected = SelectedAlert();
        if (selected == null) selectedPriceAlert = null;
        if (previous?.Price != selected?.Price) CancelPriceAlertMove();
        InvalidateVisual();
    }

    private PriceAlert? SelectedAlert() => selectedPriceAlert is { } id
        ? Array.Find(priceAlertLevels, alert => alert.Id == id) : null;

    private bool SelectPriceAlert(Point at, View view)
    {
        PriceAlert? match = null;
        double nearest = 5;
        foreach (var alert in priceAlertLevels)
        {
            double y = view.Y(alert.Price), distance = Math.Abs(at.Y - y);
            if (y < view.Plot.Top || y > view.Plot.Bottom || distance > nearest) continue;
            nearest = distance;
            match = alert;
        }
        selectedPriceAlert = match?.Id;
        if (match == null) return false;
        selectedDrawing = null;
        Start(Operation.PriceAlert, at, view, MouseButton.Left);
        InvalidateVisual();
        return true;
    }

    private static string CursorPrice(View view, double y, double step) =>
        ChartAxis.PriceLabel(view.Price(y), Math.Min(step / 10, view.Span / view.Plot.Height));

    private void MovePriceAlert(View view, double offset)
    {
        priceAlertPreview = null;
        if (Math.Abs(offset) < 3 || SelectedAlert() is not { } alert) return;
        double y = Math.Clamp(view.Y(alert.Price) + offset, view.Plot.Top, view.Plot.Bottom);
        if (double.TryParse(CursorPrice(view, y, PriceGridStep(view)), NumberStyles.Float, Russian, out double price) &&
            PriceAlert.IsPrice(price)) priceAlertPreview = price;
    }

    private void ReleasePriceAlert()
    {
        var alert = SelectedAlert();
        double? next = priceAlertPreview;
        CancelGesture();
        if (alert != null && next is { } price && alert.Price != price) PriceAlertMoved?.Invoke(alert.Id, price);
    }

    internal bool CancelPriceAlertMove()
    {
        if (drag?.Mode != Operation.PriceAlert) return false;
        CancelGesture();
        return true;
    }

    internal bool DeleteChartAnnotation()
    {
        if (SelectedAlert() is not { } alert) return DeleteDrawing();
        CancelPriceAlertMove();
        selectedPriceAlert = null;
        PriceAlertRemoved?.Invoke(alert.Id);
        InvalidateVisual();
        return true;
    }

    private IEnumerable<PriceLevel> VisiblePriceAlerts(View view)
    {
        foreach (var alert in priceAlertLevels)
        {
            bool selected = alert.Id == selectedPriceAlert;
            double price = selected ? priceAlertPreview ?? alert.Price : alert.Price;
            double y = view.Y(price);
            if (y >= view.Plot.Top && y <= view.Plot.Bottom) yield return new(price, y, selected, IsAlert: true);
        }
    }

    private void DrawPriceAlerts(DrawingContext dc, View view)
    {
        if (priceAlertLevels.Length == 0) return;
        foreach (var level in VisiblePriceAlerts(view))
            dc.DrawLine(level.Selected ? selectedAlertLine : alertLine, new Point(view.Plot.Left, level.Y),
                new Point(view.Plot.Right, level.Y));
    }

    private void LayoutPriceLevelBadges(View view)
    {
        priceLevelBadges = null;
        if (priceAlertLevels.Length == 0 && drawings.Length == 0) return;
        if (view.Plot.Height < 20) return;
        var levels = new List<PriceLevel>();
        foreach (var drawing in drawings)
        {
            if (!drawing.Horizontal) continue;
            var placed = movingAnchor is { } move && move.Original.Id == drawing.Id ? move.Preview : drawing;
            if (VisibleLine(placed, view) is { } line)
                levels.Add(new(placed.Start.Price, line.End.Y, drawing.Id == selectedDrawing));
        }
        levels.AddRange(VisiblePriceAlerts(view).OrderBy(level => level.Y));
        priceLevelBadges = levels.OrderBy(level => level.Selected)
            .Select(level => MakePriceLevelBadge(level, view.Plot)).ToList();
    }

    private Rect PriceAxisBounds(Rect plot) => new(plot.Right, plot.Top, ActualWidth - plot.Right, plot.Height);

    private PriceLevelBadge MakePriceLevelBadge(PriceLevel level, Rect plot)
    {
        const double height = 16;
        double inset = level.IsAlert ? 0 : 1;
        return new(level, new Rect(plot.Right + inset, level.Y - height / 2, ActualWidth - plot.Right - inset - 2, height));
    }

    private void DrawPriceLevelBadges(DrawingContext dc, View view, double priceStep)
    {
        if (priceLevelBadges == null) return;
        dc.PushClip(new RectangleGeometry(PriceAxisBounds(view.Plot)));
        foreach (var badge in priceLevelBadges) DrawPriceLevelBadge(dc, badge, priceStep);
        dc.Pop();
    }

    private void DrawPriceLevelBadge(DrawingContext dc, PriceLevelBadge badge, double priceStep)
    {
        var (level, bounds) = badge;
        dc.DrawRoundedRectangle(level.Selected ? accent : level.IsAlert ? warningBadge : drawingBadge, null, bounds, 3, 3);
        var foreground = level.Selected ? onAccent : levelText;
        double inset = level.IsAlert ? 4 : 3;
        double width = bounds.Width - 2 * inset;
        FormattedText label;
        if (level.IsAlert)
        {
            label = Text(PriceAlert.Format(level.Price), foreground);
            FitAxisLabel(label, width);
            for (int precision = 10; label.Width > width && precision >= 4; precision -= 2)
            {
                label = Text(level.Price.ToString($"G{precision}", Russian), foreground);
                FitAxisLabel(label, width);
            }
        }
        else label = DrawingPriceLabel(level.Price, priceStep, foreground, width);
        dc.PushClip(new RectangleGeometry(bounds));
        dc.DrawText(label, new Point(bounds.Left + inset, bounds.Top + (bounds.Height - label.Height) / 2));
        dc.Pop();
    }

    private FormattedText DrawingPriceLabel(double price, double priceStep, Brush foreground, double width)
    {
        double magnitude = Math.Abs(price);
        double resolution = priceStep / 100;
        if (magnitude > 0) resolution = Math.Min(resolution, magnitude / 10);
        var label = Text(ChartAxis.PriceLabel(price, resolution), foreground);
        // Prefer a shorter decimal, then compact exponent notation, at the same font size as the axis.
        while (label.Width > width && resolution > 0 && resolution * 10 <= Math.Min(magnitude, 1))
        {
            resolution *= 10;
            label = Text(ChartAxis.PriceLabel(price, resolution), foreground);
        }
        if (label.Width <= width) return label;
        foreach (var format in new[] { "0.##E-0", "0.#E-0", "0E-0" })
        {
            label = Text(price.ToString(format, Russian), foreground);
            if (label.Width <= width) break;
        }
        return label;
    }
}
