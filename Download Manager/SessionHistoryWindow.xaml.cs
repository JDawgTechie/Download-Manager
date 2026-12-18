using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace DownloadManager;

public partial class SessionHistoryWindow : Window
{
    private static readonly IComparer<(double Time, double Speed)> SampleTimeComparer =
        Comparer<(double Time, double Speed)>.Create((left, right) => left.Time.CompareTo(right.Time));

    private List<(double Time, double Speed)> samples;
    private double duration = 1;
    private double visibleSeconds = 1;
    private double peak;
    private bool updatingScroll;

    public SessionHistoryWindow() => InitializeComponent();

    internal void ShowHistory(List<(double Time, double Speed)> history, double elapsed, double sessionPeak)
    {
        samples = history;
        duration = Math.Max(1, elapsed);
        peak = sessionPeak;
        if (HistoryScroll.IsMouseCaptureWithin)
        {
            DrawChart();
            return;
        }
        UpdateViewport();
    }

    private void ZoomChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (HistoryScroll == null) return;
        UpdateViewport();
    }

    private double ZoomedDuration() =>
        Math.Min(duration, Math.Max(1, duration / Math.Pow(2, ZoomSlider.Value / 10)));

    private void UpdateViewport()
    {
        visibleSeconds = ZoomedDuration();
        ZoomLabel.Text = visibleSeconds >= duration ? "Fit session" : $"{duration / visibleSeconds:0.##}×";
        updatingScroll = true;
        HistoryScroll.Maximum = duration - visibleSeconds;
        HistoryScroll.ViewportSize = visibleSeconds;
        HistoryScroll.SmallChange = visibleSeconds / 10;
        HistoryScroll.LargeChange = visibleSeconds;
        HistoryScroll.Value = HistoryScroll.Maximum;
        HistoryScroll.Visibility = HistoryScroll.Maximum > 0 ? Visibility.Visible : Visibility.Collapsed;
        updatingScroll = false;
        DrawChart();
    }

    private void ScrollChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!updatingScroll) DrawChart();
    }

    private void ScrollCaptureChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!HistoryScroll.IsMouseCaptureWithin) UpdateViewport();
        }));
    }

    private void PlotSizeChanged(object sender, SizeChangedEventArgs e) => DrawChart();

    private void DrawChart()
    {
        if (Plot == null || EmptyLabel == null || HistoryScroll == null) return;
        bool hasSamples = samples?.Count > 0;
        EmptyLabel.Visibility = hasSamples ? Visibility.Collapsed : Visibility.Visible;
        if (!hasSamples)
        {
            ChartImage.Source = null;
            return;
        }

        const double left = 82;
        const double top = 12;
        double width = Plot.ActualWidth;
        double height = Plot.ActualHeight;
        if (width <= left + 16 || height <= top + 30) return;

        var bounds = new Rect(left, top, width - left - 16, height - top - 30);
        double start = HistoryScroll.Value;
        double end = start + visibleSeconds;
        double maximum = Math.Max(1, peak);
        var muted = (Brush)FindResource("MutedBrush");
        var gridPen = new Pen((Brush)FindResource("LineBrush"), 1);
        var seriesPen = new Pen((Brush)FindResource("AccentBrush"), 1.5);
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));
            int speedIntervals = Math.Max(1, Math.Min(4, (int)(bounds.Height / 20)));
            for (int i = 0; i <= speedIntervals; i++)
            {
                double y = bounds.Top + bounds.Height * i / speedIntervals;
                double speed = peak * (speedIntervals - i) / speedIntervals;
                dc.DrawLine(gridPen, new Point(bounds.Left, y), new Point(bounds.Right, y));
                var label = Label($"{Display.Bytes(speed)}/s", muted);
                dc.DrawText(label, new Point(bounds.Left - label.Width - 8, y - label.Height / 2));
            }

            for (int i = 0; i <= 5; i++)
            {
                double x = bounds.Left + bounds.Width * i / 5;
                double seconds = start + visibleSeconds * i / 5;
                var time = TimeSpan.FromSeconds(seconds);
                string elapsed = visibleSeconds < 10
                    ? time.ToString(@"m\:ss\.f")
                    : $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}";
                var label = Label(elapsed, muted);
                dc.DrawLine(gridPen, new Point(x, bounds.Top), new Point(x, bounds.Bottom));
                dc.DrawText(label, new Point(Math.Min(width - label.Width, x - label.Width / 2), bounds.Bottom + 6));
            }

            dc.PushClip(new RectangleGeometry(bounds));
            dc.DrawGeometry(null, seriesPen, BuildSeries(bounds, start, end, maximum));
            dc.Pop();
        }
        drawing.Freeze();
        ChartImage.Source = new DrawingImage(drawing);
    }

    private StreamGeometry BuildSeries(Rect bounds, double start, double end, double maximum)
    {
        int index = samples.BinarySearch((start, 0), SampleTimeComparer);
        if (index < 0) index = ~index;
        index = Math.Max(0, index - 1);

        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            bool hasPoint = false;
            int column = int.MinValue;
            Point low = default;
            Point high = default;
            void AddPoint(Point point)
            {
                if (hasPoint) path.LineTo(point, true, false);
                else path.BeginFigure(point, false, false);
                hasPoint = true;
            }
            void AddColumn()
            {
                if (low.X <= high.X)
                {
                    AddPoint(low);
                    if (high != low) AddPoint(high);
                }
                else
                {
                    AddPoint(high);
                    AddPoint(low);
                }
            }

            for (; index < samples.Count; index++)
            {
                var sample = samples[index];
                var point = new Point(bounds.Left + bounds.Width * (sample.Time - start) / visibleSeconds,
                    bounds.Bottom - bounds.Height * sample.Speed / maximum);
                int pixel = (int)Math.Floor(point.X);
                if (pixel != column)
                {
                    if (column != int.MinValue) AddColumn();
                    column = pixel;
                    low = high = point;
                }
                else
                {
                    if (point.Y < high.Y) high = point;
                    if (point.Y > low.Y) low = point;
                }
                if (sample.Time >= end) break;
            }
            if (column != int.MinValue) AddColumn();
            if (index == samples.Count && samples[samples.Count - 1].Speed == 0 && samples[samples.Count - 1].Time < end)
                AddPoint(new Point(bounds.Right, bounds.Bottom));
        }
        geometry.Freeze();
        return geometry;
    }

    private FormattedText Label(string text, Brush brush) => new FormattedText(text, CultureInfo.CurrentCulture,
        FlowDirection, new Typeface(FontFamily, FontStyle, FontWeight, FontStretch), 12, brush,
        VisualTreeHelper.GetDpi(this).PixelsPerDip);
}
