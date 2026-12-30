using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using VictusHallGuard.Services.Telemetry;
using Brush = System.Windows.Media.Brush;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace VictusHallGuard.UI;

public enum ChargeLimitStatus
{
    Off,
    Waiting,
    Stopped,
    ChargingToFull,
    Faulted
}

public partial class BatteryView : System.Windows.Controls.UserControl
{
    private const double PadLeft = 40, PadRight = 14, PadTop = 14, PadBottom = 26;
    private const int LevelDays = 7;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(10);
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    private BatteryReport? _report;
    private DateTime _loadedAt = DateTime.MinValue;
    private bool _loading;

    public BatteryView() => InitializeComponent();

    public event Action<bool>? LimitToggled;
    public event Action? FullChargeToggled;

    /// <summary>Reads the Windows battery report in the background, at most every 10 minutes.</summary>
    public async void RefreshIfStale()
    {
        if (_loading || DateTime.Now - _loadedAt < RefreshInterval)
        {
            return;
        }

        _loading = true;
        var report = await Task.Run(BatteryReport.Read);
        _loading = false;
        if (report is not null || _report is null)
        {
            ShowReport(report);
        }
    }

    public void ShowReport(BatteryReport? report)
    {
        _report = report;
        if (report is not null)
        {
            _loadedAt = DateTime.Now; // A failed read is tried again on the next visit.
        }

        HealthText.Text = report is null ? "--" : $"%{report.HealthPercent.ToString("F0", Turkish)}";
        CapacityText.Text = report is null
            ? "Windows pil raporu okunamadı."
            : $"{report.FullChargeWh.ToString("F1", Turkish)} Wh  •  Fabrika {report.DesignWh.ToString("F1", Turkish)} Wh";
        CycleText.Text = report?.EquivalentCycles is { } cycles ? $"≈ {cycles.ToString("F0", Turkish)}" : "--";
        CycleNote.Text = report?.TrackedSince is { } since ? $"{since.ToString("d MMM yyyy", Turkish)} tarihinden beri" : "";
        ChargeCountText.Text = report is null ? "--" : $"{report.RecentChargeCount} kez";
        DrawCharts();
    }

    public void ShowLimit(ChargeLimitStatus status)
    {
        LimitCheck.IsChecked = status != ChargeLimitStatus.Off;
        FullChargeButton.IsEnabled = status != ChargeLimitStatus.Off;
        FullChargeButton.Opacity = FullChargeButton.IsEnabled ? 1 : 0.4;
        FullChargeButton.Content = status == ChargeLimitStatus.ChargingToFull ? "Tam şarjı iptal et" : "Bir kez %100 doldur";
        LimitStateText.Text = status switch
        {
            ChargeLimitStatus.Off => "Kapalı: pil %100'e kadar dolar.",
            ChargeLimitStatus.Stopped => "Şarj durduruldu, pil korunuyor.",
            ChargeLimitStatus.ChargingToFull => "Pil bir kez %100'e kadar doldurulacak.",
            ChargeLimitStatus.Faulted => "⚠ BIOS komutu doğrulamadı, pil korunmuyor.",
            _ => "Açık: şarj %80'e gelince duracak."
        };
        LimitStateText.Foreground = Ink(status == ChargeLimitStatus.Faulted ? "SwissAmber" : "InkBody");
    }

    private void Limit_Click(object sender, RoutedEventArgs e) => LimitToggled?.Invoke(LimitCheck.IsChecked == true);
    private void FullCharge_Click(object sender, RoutedEventArgs e) => FullChargeToggled?.Invoke();
    private void Canvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawCharts();

    private Brush Ink(string key) => (Brush)FindResource(key);

    private void DrawCharts()
    {
        var health = (_report?.HealthHistory ?? []).Select(p => (p.Date, p.Percent)).ToList();
        if (_report is not null)
        {
            health.Add((_loadedAt, _report.HealthPercent)); // End on the same value as the headline.
        }

        double floor = health.Count == 0 ? 50 : Math.Min(50, Math.Floor(health.Min(p => p.Percent) / 10) * 10);
        DrawChart(HealthCanvas, health, floor, "MMM", "d MMM yyyy", markLast: true);

        var levels = _report?.Levels ?? [];
        var cutoff = levels.Count == 0 ? DateTime.MinValue : levels[^1].Time.AddDays(-LevelDays);
        levels = levels.Where(p => p.Time >= cutoff).ToList();
        var map = DrawChart(LevelCanvas, levels.Select(p => (p.Time, p.Percent)).ToList(), 0, "d MMM", "d MMM HH:mm", markLast: false);
        if (map is null)
        {
            return;
        }

        for (int i = 0; i + 1 < levels.Count; i++)
        {
            if (levels[i].OnAc)
            {
                double x = map(levels[i].Time);
                Place(LevelCanvas, new Rectangle { Width = Math.Max(1, map(levels[i + 1].Time) - x), Height = 4, Fill = Ink("InkMuted") }, x, LevelCanvas.ActualHeight - PadBottom + 2);
            }
        }
    }

    /// <summary>Draws one percentage line with hover values. Returns the time-to-x mapping, or null if nothing was drawn.</summary>
    private Func<DateTime, double>? DrawChart(Canvas canvas, List<(DateTime Time, double Percent)> data, double floor, string axisFormat, string tipFormat, bool markLast)
    {
        canvas.Children.Clear();
        double plotW = canvas.ActualWidth - PadLeft - PadRight, plotH = canvas.ActualHeight - PadTop - PadBottom;
        if (plotW < 40 || plotH < 40)
        {
            return null;
        }

        if (data.Count < 2 || data[^1].Time <= data[0].Time)
        {
            Place(canvas, Label("Yeterli kayıt yok", plotW, TextAlignment.Center), PadLeft, PadTop + plotH / 2 - 8);
            return null;
        }

        double Y(double percent) => PadTop + plotH * (100 - percent) / (100 - floor);
        double step = 100 - floor > 60 ? 25 : 10;
        for (double level = 100; level >= floor; level -= step)
        {
            canvas.Children.Add(new Line { X1 = PadLeft, X2 = PadLeft + plotW, Y1 = Y(level), Y2 = Y(level), Stroke = Ink("RuleSoft"), StrokeThickness = 1 });
            Place(canvas, Label($"%{level:F0}", 34, TextAlignment.Right), 0, Y(level) - 8);
        }

        double span = (data[^1].Time - data[0].Time).TotalSeconds;
        double X(DateTime time) => PadLeft + plotW * (time - data[0].Time).TotalSeconds / span;

        const int ticks = 4;
        for (int i = 0; i < ticks; i++)
        {
            var time = data[0].Time.AddSeconds(span * i / (ticks - 1));
            double left = i == 0 ? PadLeft : i == ticks - 1 ? PadLeft + plotW - 60 : X(time) - 30;
            var align = i == 0 ? TextAlignment.Left : i == ticks - 1 ? TextAlignment.Right : TextAlignment.Center;
            Place(canvas, Label(time.ToString(axisFormat, Turkish), 60, align), left, canvas.ActualHeight - 17);
        }

        canvas.Children.Add(new Polyline
        {
            Points = new PointCollection(data.Select(p => new Point(X(p.Time), Y(p.Percent)))),
            Stroke = Ink("SwissCobalt"),
            StrokeThickness = 2,
            StrokeLineJoin = PenLineJoin.Round
        });

        if (markLast)
        {
            var last = data[^1];
            Place(canvas, new Ellipse { Width = 8, Height = 8, Fill = Ink("SwissCobalt") }, X(last.Time) - 4, Y(last.Percent) - 4);
            var label = Label($"%{last.Percent:F0}", 40, TextAlignment.Right);
            label.Foreground = Ink("InkBlack");
            Place(canvas, label, X(last.Time) - 36, Y(last.Percent) + 7);
        }

        var hoverLine = new Line { Y1 = PadTop, Y2 = PadTop + plotH, Stroke = Ink("InkMuted"), StrokeThickness = 1, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        var hoverText = Label("", 130, TextAlignment.Center);
        hoverText.Foreground = Ink("InkBlack");
        hoverText.Background = Ink("PaperSubtle");
        hoverText.Visibility = Visibility.Collapsed;
        hoverText.IsHitTestVisible = false;
        var hitArea = new Rectangle { Width = plotW, Height = plotH, Fill = System.Windows.Media.Brushes.Transparent };
        hitArea.MouseMove += (_, e) =>
        {
            double x = e.GetPosition(canvas).X;
            var nearest = data.MinBy(p => Math.Abs(X(p.Time) - x));
            hoverLine.X1 = hoverLine.X2 = X(nearest.Time);
            hoverText.Text = $"{nearest.Time.ToString(tipFormat, Turkish)}  %{nearest.Percent:F0}";
            Canvas.SetLeft(hoverText, Math.Clamp(X(nearest.Time) - 65, PadLeft, PadLeft + plotW - 130));
            hoverLine.Visibility = hoverText.Visibility = Visibility.Visible;
        };
        hitArea.MouseLeave += (_, _) => hoverLine.Visibility = hoverText.Visibility = Visibility.Collapsed;
        canvas.Children.Add(hoverLine);
        Place(canvas, hoverText, PadLeft, 0);
        Place(canvas, hitArea, PadLeft, PadTop);
        return X;
    }

    private TextBlock Label(string text, double width, TextAlignment align) => new()
    {
        Text = text,
        Width = width,
        TextAlignment = align,
        FontFamily = (System.Windows.Media.FontFamily)FindResource("FontMono"),
        FontSize = 10,
        Foreground = Ink("InkMuted")
    };

    private static void Place(Canvas canvas, UIElement element, double left, double top)
    {
        Canvas.SetLeft(element, left);
        Canvas.SetTop(element, top);
        canvas.Children.Add(element);
    }
}
