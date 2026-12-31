using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using VictusHallGuard.Models;
using VictusHallGuard.Services.Telemetry;

namespace VictusHallGuard.UI;

/// <summary>What the widget's background list can do; the owner of the config and the event log implements it.</summary>
public sealed record BackgroundListActions(
    Func<IReadOnlyList<BackgroundItem>, Task<string>> Close,
    Action<string> HideApp,
    Action RestoreHidden);

public partial class FloatingWidgetWindow : Window
{
    private readonly Action _onOpenMain;
    private readonly Action _onHibernate;
    private readonly Action _onHide;
    private readonly Action<bool> _onTopmostChanged;
    private readonly Action<double, double> _onPositionChanged;

    private readonly BackgroundListActions _background;

    private const double RestingOpacity = 0.4;

    private bool _hasSavedPosition;
    private bool _hasAlert;
    private double _targetOpacity = RestingOpacity;
    private System.Windows.Point _chosenPosition;

    private IReadOnlyList<BackgroundItem> _items = [];
    private readonly Dictionary<string, (TextBlock Detail, TextBlock Memory)> _rows = new();
    private TextBlock? _appsHeader;
    private DateTime _popupClosedAt;
    private bool _isClosingItems;

    public FloatingWidgetWindow(
        bool topmost,
        double? savedLeft,
        double? savedTop,
        Action onOpenMain,
        Action onHibernate,
        Action onHide,
        Action<bool> onTopmostChanged,
        Action<double, double> onPositionChanged,
        BackgroundListActions background)
    {
        InitializeComponent();

        _onOpenMain = onOpenMain;
        _onHibernate = onHibernate;
        _onHide = onHide;
        _onTopmostChanged = onTopmostChanged;
        _onPositionChanged = onPositionChanged;
        _background = background;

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

        _chosenPosition = new(Left, Top);
        ClampToVirtualScreen();
    }

    private void ClampToVirtualScreen()
    {
        double minX = SystemParameters.VirtualScreenLeft;
        double minY = SystemParameters.VirtualScreenTop;
        double maxX = minX + SystemParameters.VirtualScreenWidth - Math.Max(ActualWidth, 180);
        double maxY = minY + SystemParameters.VirtualScreenHeight - Math.Max(ActualHeight, 36);

        Left = Math.Clamp(_chosenPosition.X, minX, Math.Max(minX, maxX));
        Top = Math.Clamp(_chosenPosition.Y, minY, Math.Max(minY, maxY));
    }

    /// <summary>The widget grows when the background count appears; keep it on screen, and return it when it shrinks.</summary>
    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsLoaded) ClampToVirtualScreen();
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

        _hasAlert = d.State != GuardState.Normal;
        UpdateOpacity();
    }

    /// <summary>Fades the bar while it is not in use. A warning always keeps it fully visible.</summary>
    private void UpdateOpacity()
    {
        double target = IsMouseOver || BackgroundPopup.IsOpen || ContextMenu.IsOpen || _hasAlert ? 1.0 : RestingOpacity;
        if (target == _targetOpacity) return;
        _targetOpacity = target;
        ShellBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(150)));
    }

    private void Window_MouseEnterOrLeave(object sender, System.Windows.Input.MouseEventArgs e) => UpdateOpacity();
    private void Menu_OpenedOrClosed(object sender, RoutedEventArgs e) => UpdateOpacity();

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
            _chosenPosition = new(Left, Top);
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

    public void UpdateBackgroundItems(IReadOnlyList<BackgroundItem> items, bool hasHiddenApps)
    {
        bool sameRows = items.Select(i => i.Id + i.Title).SequenceEqual(_items.Select(i => i.Id + i.Title));
        _items = items;

        BackgroundCountText.Text = items.Count.ToString();
        BackgroundBtn.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RestoreHiddenMenuItem.Visibility = hasHiddenApps ? Visibility.Visible : Visibility.Collapsed;

        // Rebuilding would close an open context menu, so only the numbers change while the rows stay the same.
        if (!sameRows) RebuildRows();
        foreach (var item in items)
        {
            _rows[item.Id].Detail.Text = DetailText(item);
            _rows[item.Id].Memory.Text = MemoryText(item.MemoryBytes);
        }
        if (_appsHeader is not null)
        {
            _appsHeader.Text = $"ARKADA AÇIK  •  {MemoryText(items.Where(i => i.AppKey is not null).Sum(i => i.MemoryBytes))}";
        }

        // With nothing left to show, keep the popup only while it still reports what was closed.
        if (items.Count == 0 && BackgroundStatusText.Text.Length == 0) BackgroundPopup.IsOpen = false;
    }

    private void RebuildRows()
    {
        BackgroundList.Children.Clear();
        _rows.Clear();
        var apps = _items.Where(i => i.AppKey is not null).ToList();
        var servers = _items.Where(i => i.AppKey is null).ToList();

        _appsHeader = apps.Count > 0 ? AddHeader("") : null;
        apps.ForEach(AddRow);
        if (servers.Count > 0) AddHeader("YEREL SUNUCULAR").Margin = new Thickness(0, apps.Count > 0 ? 10 : 0, 0, 4);
        servers.ForEach(AddRow);

        CloseAllBtn.Visibility = apps.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private TextBlock AddHeader(string text)
    {
        var header = NewText(text, "FontMono", 9.5, "InkMuted");
        header.FontWeight = FontWeights.Bold;
        header.Margin = new Thickness(0, 0, 0, 4);
        BackgroundList.Children.Add(header);
        return header;
    }

    private void AddRow(BackgroundItem item)
    {
        var title = NewText(item.Title, "FontUi", 12.5, "InkBlack");
        var detail = NewText("", "FontUi", 11, "InkMuted");
        var memory = NewText("", "FontMono", 11, "InkBody");
        detail.Visibility = item.AppKey is null ? Visibility.Visible : Visibility.Collapsed;
        memory.Margin = new Thickness(8, 0, 4, 0);

        var close = new System.Windows.Controls.Button
        {
            Content = "✕",
            ToolTip = $"{item.Title} kapat",
            Style = (Style)FindResource("HeaderChromeButton"),
            Width = 26,
            Height = 24
        };
        System.Windows.Automation.AutomationProperties.SetName(close, $"{item.Title} kapat");
        close.Click += async (_, _) => await CloseItemsAsync([item]);

        var row = new DockPanel { Background = System.Windows.Media.Brushes.Transparent, ToolTip = item.ToolTip, Height = item.AppKey is null ? 38 : 26 };
        DockPanel.SetDock(close, Dock.Right);
        DockPanel.SetDock(memory, Dock.Right);
        var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        label.Children.Add(title);
        label.Children.Add(detail);
        row.Children.Add(close);
        row.Children.Add(memory);
        row.Children.Add(label);

        if (item.AppKey is { } key)
        {
            var hide = new MenuItem { Header = "Bunu Gösterme" };
            hide.Click += (_, _) => _background.HideApp(key);
            row.ContextMenu = new ContextMenu { Items = { hide } };
        }

        _rows[item.Id] = (detail, memory);
        BackgroundList.Children.Add(row);
    }

    private TextBlock NewText(string text, string font, double size, string brush) => new()
    {
        Text = text,
        FontFamily = (System.Windows.Media.FontFamily)FindResource(font),
        FontSize = size,
        Foreground = (System.Windows.Media.Brush)FindResource(brush),
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    private static string MemoryText(long bytes) => $"{bytes / (1024.0 * 1024.0):F0} MB";

    /// <summary>Servers show their project and age, which is how a forgotten one stands out.</summary>
    private static string DetailText(BackgroundItem item)
    {
        if (item.AppKey is not null) return "";
        var age = DateTime.UtcNow - item.Roots[0].StartTimeUtc;
        string ageText = age.TotalDays >= 1 ? $"{(int)age.TotalDays} gün"
            : age.TotalHours >= 1 ? $"{(int)age.TotalHours} sa"
            : $"{Math.Max(0, (int)age.TotalMinutes)} dk";
        return item.Detail is null ? ageText : $"{item.Detail} • {ageText}";
    }

    private async Task CloseItemsAsync(IReadOnlyList<BackgroundItem> items)
    {
        if (_isClosingItems) return;
        _isClosingItems = true;
        BackgroundList.IsEnabled = CloseAllBtn.IsEnabled = false;
        ShowStatus("Kapatılıyor…");
        try
        {
            ShowStatus(await _background.Close(items));
        }
        finally
        {
            _isClosingItems = false;
            BackgroundList.IsEnabled = CloseAllBtn.IsEnabled = true;
        }
    }

    private void ShowStatus(string text)
    {
        BackgroundStatusText.Text = text;
        BackgroundStatusText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void CloseAll_Click(object sender, RoutedEventArgs e) =>
        await CloseItemsAsync(_items.Where(i => i.AppKey is not null).ToList());

    private void Background_Click(object sender, RoutedEventArgs e)
    {
        // Pressing the button already closed an open popup, so the click must not open it again.
        if (DateTime.UtcNow - _popupClosedAt < TimeSpan.FromMilliseconds(250)) return;
        if (!_isClosingItems) ShowStatus("");
        BackgroundPopup.IsOpen = true;
        UpdateOpacity();
    }

    private void BackgroundPopup_Closed(object? sender, EventArgs e)
    {
        _popupClosedAt = DateTime.UtcNow;
        UpdateOpacity();
    }

    // Popup clicks bubble to the window, where they would start a drag or open the main panel.
    private void Popup_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void RestoreHidden_Click(object sender, RoutedEventArgs e) => _background.RestoreHidden();
}
