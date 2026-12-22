using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using VictusHallGuard.Models;

namespace VictusHallGuard.UI;

public partial class FloatingWidgetWindow : Window
{
    private readonly Action _onOpenMain;
    private readonly Action _onHibernate;
    private readonly Action _onHide;
    private readonly Action<bool> _onTopmostChanged;
    private readonly Action<double, double> _onPositionChanged;

    private bool _hasSavedPosition;

    public FloatingWidgetWindow(
        bool topmost,
        double? savedLeft,
        double? savedTop,
        Action onOpenMain,
        Action onHibernate,
        Action onHide,
        Action<bool> onTopmostChanged,
        Action<double, double> onPositionChanged)
    {
        InitializeComponent();

        _onOpenMain = onOpenMain;
        _onHibernate = onHibernate;
        _onHide = onHide;
        _onTopmostChanged = onTopmostChanged;
        _onPositionChanged = onPositionChanged;

        Topmost = topmost;
        TopmostMenuItem.IsChecked = topmost;

        if (savedLeft.HasValue && savedTop.HasValue)
        {
            _hasSavedPosition = true;
            Left = savedLeft.Value;
            Top = savedTop.Value;
        }

        Loaded += FloatingWidgetWindow_Loaded;
    }

    private void FloatingWidgetWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_hasSavedPosition)
        {
            var work = SystemParameters.WorkArea;
            Left = work.Right - ActualWidth - 18;
            Top = work.Top + 18;
        }
        else
        {
            ClampToVirtualScreen();
        }
    }

    private void ClampToVirtualScreen()
    {
        double minX = SystemParameters.VirtualScreenLeft;
        double minY = SystemParameters.VirtualScreenTop;
        double maxX = minX + SystemParameters.VirtualScreenWidth - Math.Max(ActualWidth, 180);
        double maxY = minY + SystemParameters.VirtualScreenHeight - Math.Max(ActualHeight, 36);

        Left = Math.Clamp(Left, minX, Math.Max(minX, maxX));
        Top = Math.Clamp(Top, minY, Math.Max(minY, maxY));
    }

    public void UpdateTelemetry(TelemetrySnapshot s, GuardDecision d)
    {
        CpuTempText.Text = s.CpuTempC.HasValue ? $"{s.CpuTempC.Value:F0}°" : "--°";
        CpuPowerText.Text = s.CpuPackagePowerW.HasValue ? $"{s.CpuPackagePowerW.Value:F0}W" : "--W";

        if (s.GpuTempC.HasValue)
        {
            GpuTempText.Text = $"{s.GpuTempC.Value:F0}°";
            string gpuHex = s.GpuTempC.Value >= 80.0 ? "#EF4444"
                : s.GpuTempC.Value >= 70.0 ? "#FBBF24"
                : "#60A5FA";
            GpuTempText.Foreground = BrushFromHex(gpuHex);
        }
        else
        {
            GpuTempText.Text = s.GpuState == GpuState.D3ColdOrSleeping ? "UYKU" : "--";
            GpuTempText.Foreground = BrushFromHex("#7A8394");
        }

        (string ledHex, string borderHex, string cpuHex) = d.State switch
        {
            GuardState.Warning => ("#FBBF24", "#78350F", "#FDE68A"),
            GuardState.Critical or GuardState.EmergencyCountdown or GuardState.EmergencyTriggered => ("#EF4444", "#991B1B", "#FCA5A5"),
            GuardState.SensorDegraded => ("#FBBF24", "#78350F", "#F3F5F8"),
            _ => ("#34D399", "#2A303B", "#F3F5F8")
        };

        LedDot.Fill = BrushFromHex(ledHex);
        ShellBorder.BorderBrush = BrushFromHex(borderHex);
        CpuTempText.Foreground = BrushFromHex(cpuHex);
    }

    private static SolidColorBrush BrushFromHex(string hex) =>
        new((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            _onOpenMain();
            return;
        }

        try
        {
            DragMove();
            ClampToVirtualScreen();
            _hasSavedPosition = true;
            _onPositionChanged(Left, Top);
        }
        catch
        {
            // Ignore drag interruption errors.
        }
    }

    private void OpenMain_Click(object sender, RoutedEventArgs e) => _onOpenMain();
    private void Hibernate_Click(object sender, RoutedEventArgs e) => _onHibernate();
    private void HideWidget_Click(object sender, RoutedEventArgs e) => _onHide();

    private void ToggleTopmost_Click(object sender, RoutedEventArgs e)
    {
        bool isTopmost = TopmostMenuItem.IsChecked;
        Topmost = isTopmost;
        _onTopmostChanged(isTopmost);
    }
}
