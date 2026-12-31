using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Text;
using System.Globalization;
using System.Media;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using VictusHallGuard.Models;
using VictusHallGuard.Services.Guard;
using VictusHallGuard.Services.Telemetry;
using VictusHallGuard.UI;

namespace VictusHallGuard;

public partial class MainWindow : Window
{
    private readonly AppConfig _config;
    private readonly CompositeTelemetryService _telemetry;
    private readonly ThermalGuardEngine _engine;
    private readonly PowerMitigationService _power;
    private readonly HpWmiFanController _fanController;
    private readonly HpChargeLimiter _chargeLimiter;
    private readonly JsonlEventLogger _logger;
    private readonly SessionStats _sessionStats = new();
    private readonly TopCpuProcessService _topCpu = new();
    private readonly BackgroundAppService _backgroundApps = new();
    private readonly GpuWakeAuditService _gpuWakeAudit = new();
    private readonly SystemIntegrationService _integration = new();
    private readonly GlobalHotkeyService _hotkeys;
    private readonly DispatcherTimer _pollTimer;
    private readonly NotifyIcon _trayIcon;
    private ToolStripMenuItem? _trayWidgetItem;
    private FloatingWidgetWindow? _floatingWidget;

    private readonly Queue<double?> _cpuHistory = new();
    private readonly Queue<double?> _gpuHistory = new();
    private const int MaxHistoryPoints = 60; // 60 * 2s = 120 seconds

    private double? _lastCpuTemp;
    private GuardState _lastLoggedState = GuardState.Normal;
    private DateTimeOffset _lastBalloonAtUtc = DateTimeOffset.MinValue;
    private bool _isExiting;
    private bool _countdownOpen;
    private bool _chargeLimitFaulted;
    private bool _backgroundScanRunning;
    private bool _backgroundScanFaulted;
    private System.Drawing.Color? _lastTrayColor;
    private int? _lastTrayRoundedTemp;
    private bool _loggedMaxFan;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);

    public MainWindow(bool startMinimized = false)
    {
        InitializeComponent();

        _config = AppConfig.LoadOrDefault();
        _telemetry = new CompositeTelemetryService();
        _engine = new ThermalGuardEngine();
        _power = new PowerMitigationService();
        _fanController = new HpWmiFanController(restoreFirst: _config.EnableAutoMaxFan || _config.EnableSmartFan);
        _chargeLimiter = new HpChargeLimiter(restoreFirst: _config.ChargeLimitNeedsRestore);
        _logger = new JsonlEventLogger();

        if (_power.RecoverUnfinishedJournalIfPresent())
        {
            AppendEvent("WARN", "Recovery", "Önceki oturumdan kalan güç kısıtlaması geri yüklendi.", null, null, null, GuardState.Normal);
        }

        LoadConfigToUi();
        BatteryPage.LimitToggled += OnChargeLimitToggled;
        BatteryPage.FullChargeToggled += OnFullChargeToggled;
        UpdateChargeLimitUi();

        _trayIcon = CreateTrayIcon();
        UpdateTrayIcon(null, System.Drawing.Color.FromArgb(16, 185, 129));
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _hotkeys = new GlobalHotkeyService(
            onHibernateHotkey: () => Dispatcher.Invoke(TriggerQuickHotkeyHibernate),
            onMonitorOffHotkey: () => Dispatcher.Invoke(() => _power.TurnOffMonitor()));
        _hotkeys.Attach(this, _config.EnableGlobalHotkeys);

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(_config.PollIntervalMs) };
        _pollTimer.Tick += PollTimer_Tick;
        _pollTimer.Start();

        AppendEvent("INFO", "Startup", $"VictusHallGuard başlatıldı ({(_config.EnableSmartFan ? "Akıllı Fan açık" : _config.EnableAutoMaxFan ? "Otomatik Max Fan açık" : "Zero-EC-Write")}, S4 Hibernate koruması aktif).", null, null, null, GuardState.Normal);

        DrawArcGauge(null);
        if (_config.ShowFloatingWidget)
        {
            SetFloatingWidgetVisible(true, saveConfig: false);
        }

        PollOnce();

        if (startMinimized)
        {
            Hide();
        }
    }

    private NotifyIcon CreateTrayIcon()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Paneli Aç", null, (_, _) => ShowFromTray());
        _trayWidgetItem = new ToolStripMenuItem("Yüzer Widget'ı Göster")
        {
            CheckOnClick = false,
            Checked = _config.ShowFloatingWidget
        };
        _trayWidgetItem.Click += (_, _) => Dispatcher.Invoke(() => SetFloatingWidgetVisible(!_config.ShowFloatingWidget));
        menu.Items.Add(_trayWidgetItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Çantaya Koy (Hibernate S4)", null, (_, _) => TriggerSafeHibernate());
        menu.Items.Add("Ekranı Kapat", null, (_, _) => _power.TurnOffMonitor());
        menu.Items.Add("Oturumu Açık Tut (Bypass) Değiştir", null, (_, _) => Dispatcher.Invoke(() => ToggleBypass_Click(this, new RoutedEventArgs())));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Çıkış (Güç Ayarlarını Geri Yükle)", null, (_, _) => ExitApplication());

        var icon = new NotifyIcon
        {
            Visible = true,
            Text = "VictusHallGuard — Başlatılıyor",
            ContextMenuStrip = menu
        };
        icon.DoubleClick += (_, _) => ShowFromTray();
        return icon;
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            // The BIOS does not reliably release the fans by itself, so never sleep with them engaged.
            Dispatcher.Invoke(() =>
            {
                _engine.ResetAfterHibernateOrResume();
                _fanController.RestoreAutoFan(TimeSpan.FromSeconds(2));
            });
        }
        else if (e.Mode == PowerModes.Resume)
        {
            _telemetry.NotifySystemResumed(_config.ResumeGracePeriodSeconds);
            _engine.ResetAfterHibernateOrResume();
            Dispatcher.Invoke(() =>
                AppendEvent("INFO", "Power", $"Sistem uyandı — {_config.ResumeGracePeriodSeconds} sn ACPI bekleme süresi aktif.", null, null, null, GuardState.Normal));
        }
    }

    private void PollTimer_Tick(object? sender, EventArgs e) => PollOnce();

    private void PollOnce()
    {
        bool windowVisible = IsVisible && WindowState != WindowState.Minimized;
        var snapshot = _telemetry.Sample(_config, includeReadOnlyFans: windowVisible);
        var decision = _engine.Evaluate(snapshot, _config);

        if (decision.ShouldCapCpuBoost && !_power.IsBoostCapped)
        {
            if (_power.ApplyBoostCap(_config.CriticalMaxProcessorStatePercent, _config.UsePerfBoostModeDisable))
            {
                string modeNote = _config.UsePerfBoostModeDisable ? " + Boost kapalı" : "";
                AppendEvent("WARN", "Mitigation", $"CPU Boost sınırlandı (Max {_config.CriticalMaxProcessorStatePercent}%{modeNote}).", snapshot.CpuTempC, snapshot.CpuPackagePowerW, snapshot.GpuTempC, decision.State);
            }
        }
        else if (!decision.ShouldCapCpuBoost && _power.IsBoostCapped)
        {
            _power.RestoreOriginalPowerSettings();
            AppendEvent("INFO", "Mitigation", "CPU Boost ayarları orijinal değerine geri yüklendi.", snapshot.CpuTempC, snapshot.CpuPackagePowerW, snapshot.GpuTempC, decision.State);
        }

        // Like the fan reader, stay off the HP BIOS interface while ACPI settles after resume.
        int fanTarget = decision.ShouldEnableMaxFan ? HpWmiFanController.Max : decision.SmartFanLevel;
        var fanTransition = snapshot.IsInResumeGracePeriod
            ? BiosTransition.None
            : _fanController.Sync(fanTarget, DateTimeOffset.UtcNow);
        bool isMaxFan = _fanController.IsMaxFanActive;
        switch (fanTransition)
        {
            case BiosTransition.Engaged when !isMaxFan:
                AppendEvent("INFO", "Fan", $"Akıllı Fan devrede ({_fanController.ActiveLevel * 100} RPM, CPU {snapshot.CpuTempC?.ToString("F0") ?? "--"}°C).", snapshot.CpuTempC, snapshot.CpuPackagePowerW, snapshot.GpuTempC, decision.State);
                break;
            case BiosTransition.Engaged:
            case BiosTransition.None when isMaxFan && !_loggedMaxFan:
                AppendEvent("WARN", "Fan", $"Otomatik Max Fan açıldı (CPU {snapshot.CpuTempC?.ToString("F0") ?? "--"}°C, GPU {snapshot.GpuTempC?.ToString("F0") ?? "--"}°C).", snapshot.CpuTempC, snapshot.CpuPackagePowerW, snapshot.GpuTempC, decision.State);
                break;
            case BiosTransition.None when !isMaxFan && _loggedMaxFan && _fanController.IsActive:
                AppendEvent("INFO", "Fan", "Tam hız bitti; Akıllı Fan devam ediyor.", snapshot.CpuTempC, snapshot.CpuPackagePowerW, snapshot.GpuTempC, decision.State);
                break;
            case BiosTransition.Restored:
                AppendEvent("INFO", "Fan", "Fanlar BIOS Otomatik moduna geri bırakıldı.", snapshot.CpuTempC, snapshot.CpuPackagePowerW, snapshot.GpuTempC, decision.State);
                break;
            case BiosTransition.Faulted:
                AppendEvent("WARN", "Fan", "HP BIOS fan komutuna yanıt vermiyor; daha sonra yeniden denenecek.", snapshot.CpuTempC, snapshot.CpuPackagePowerW, snapshot.GpuTempC, decision.State);
                break;
        }

        _loggedMaxFan = isMaxFan;

        SyncChargeLimit(snapshot, decision.State);

        if (decision.State != _lastLoggedState)
        {
            if (decision.State == GuardState.Critical && _config.EnableCriticalAudioAlert)
            {
                try { SystemSounds.Exclamation.Play(); } catch { /* ignore audio errors */ }
            }

            string sev = decision.State is GuardState.Critical or GuardState.EmergencyCountdown or GuardState.EmergencyTriggered ? "CRIT"
                : decision.State is GuardState.Warning or GuardState.SensorDegraded ? "WARN" : "INFO";
            AppendEvent(sev, "State", decision.StatusMessage, snapshot.CpuTempC, snapshot.CpuPackagePowerW, snapshot.GpuTempC, decision.State);
            if (!windowVisible &&
                decision.State is GuardState.Warning or GuardState.Critical &&
                (DateTimeOffset.UtcNow - _lastBalloonAtUtc).TotalMinutes >= 5.0)
            {
                _lastBalloonAtUtc = DateTimeOffset.UtcNow;
                var tipIcon = decision.State == GuardState.Critical ? ToolTipIcon.Error : ToolTipIcon.Warning;
                _trayIcon.ShowBalloonTip(4000, "VictusHallGuard", decision.StatusMessage, tipIcon);
            }
            _lastLoggedState = decision.State;
        }

        _sessionStats.Record(snapshot, decision, _config.PollIntervalMs / 1000.0);
        _lastCpuTemp = snapshot.CpuTempC;
        try
        {
            UpdateHistory(snapshot.CpuTempC, snapshot.GpuTempC);
            UpdateUi(snapshot, decision);
            UpdateChargeLimitUi();

            if (windowVisible)
            {
                UpdateTopCpuStrip(_topCpu.SampleTopGrouped(3));
            }
        }
        catch (Exception ex) when (System.Windows.Application.Current is App app)
        {
            // A drawing error must not skip the emergency handling below.
            app.HandleUiError(ex);
        }

        _ = RefreshBackgroundAppsAsync();

        if (decision.ShouldShowEmergencyCountdown && !_countdownOpen)
        {
            ShowEmergencyCountdown(decision.EmergencyReason, isDryRun: false, snapshot.CpuTempC);
        }
        else if (decision.ShouldHibernateNow && !_countdownOpen)
        {
            TriggerSafeHibernate();
        }
    }

    private void SyncChargeLimit(TelemetrySnapshot s, GuardState state)
    {
        if (s.IsInResumeGracePeriod)
        {
            return;
        }

        var transition = _chargeLimiter.Sync(_config.EnableChargeLimit, s.BatteryPercent, DateTimeOffset.UtcNow);
        SaveChargeRestoreFlag();

        // A BIOS without this switch fails on every retry, so log only the first failure.
        if (transition == BiosTransition.Faulted && !_chargeLimitFaulted)
        {
            AppendEvent("WARN", "Battery", "HP BIOS şarj komutunu doğrulamadı; daha sonra yeniden denenecek.", s.CpuTempC, s.CpuPackagePowerW, s.GpuTempC, state);
        }
        else if (transition is BiosTransition.Engaged or BiosTransition.Restored)
        {
            AppendEvent("INFO", "Battery", transition == BiosTransition.Engaged ? $"Pil koruma: şarj durduruldu (%{s.BatteryPercent})." : "Pil koruma: normal şarja dönüldü.", s.CpuTempC, s.CpuPackagePowerW, s.GpuTempC, state);
        }

        if (transition != BiosTransition.None)
        {
            _chargeLimitFaulted = transition == BiosTransition.Faulted;
        }
    }

    private void SaveChargeRestoreFlag()
    {
        if (_config.ChargeLimitNeedsRestore == _chargeLimiter.NeedsRestore)
        {
            return;
        }

        _config.ChargeLimitNeedsRestore = _chargeLimiter.NeedsRestore;
        try
        {
            _config.Save();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            // A locked config file must not interrupt thermal protection; the next save carries the flag.
        }
    }

    private void ShowEmergencyCountdown(EmergencyReason reason, bool isDryRun, double? cpuTemp, int? overrideSeconds = null)
    {
        _countdownOpen = true;
        try
        {
            string title = reason switch
            {
                EmergencyReason.ThermalEmergency => "ACİL TERMAL KORUMA",
                EmergencyReason.LowBatteryGuard => "DÜŞÜK PİL KORUMASI",
                _ => "UNUTULAN KAPAK KORUMASI"
            };

            string msg = reason switch
            {
                EmergencyReason.ThermalEmergency => $"CPU sıcaklığı {cpuTemp?.ToString("F1") ?? "≥95"}°C seviyesine ulaştı. İşlemciyi ve ekranı korumak için Hibernate (S4) başlatılacak.",
                EmergencyReason.LowBatteryGuard => $"Pil seviyesi %{_config.LowBatteryHibernatePercent} altına düştü. Veri kaybını önlemek için güvenli Hibernate (S4) başlatılacak.",
                _ => overrideSeconds.HasValue
                    ? "Kısayol (Ctrl+Alt+H) tetiklendi. Cihaz güvenli Hibernate (S4) moduna alınacak."
                    : "Hall sensörü sökülü olduğu için uzun süreli hareketsizlik algılandı. Çantada veya kapalı kapakta ısınmayı önlemek için Hibernate (S4) başlatılacak."
            };

            var win = new EmergencyCountdownWindow(title, msg, overrideSeconds ?? _config.EmergencyCountdownSeconds, isDryRun);
            win.ShowDialog();

            if (win.UserCancelled)
            {
                _engine.SnoozeEmergency(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(10));
                AppendEvent("INFO", "Emergency", isDryRun ? "Kuru test iptal edildi." : "Acil Hibernate 10 dk ertelendi.", cpuTemp, null, null, _engine.CurrentState);
            }
            else if (win.ShouldExecuteHibernate)
            {
                TriggerSafeHibernate();
            }
            else if (isDryRun)
            {
                AppendEvent("INFO", "DryRun", "Kuru test geri sayımı tamamlandı (gerçek Hibernate yapılmadı).", cpuTemp, null, null, _engine.CurrentState);
            }
        }
        finally
        {
            _countdownOpen = false;
        }
    }

    private void TriggerSafeHibernate()
    {
        AppendEvent("CRIT", "Hibernate", "Güvenli Hibernate (S4) tetikleniyor (0W / 0°C).", null, null, null, GuardState.EmergencyTriggered);
        _fanController.RestoreAutoFan(TimeSpan.FromSeconds(2));
        _engine.ResetAfterHibernateOrResume();
        _power.TriggerHibernateS4();
    }

    private void UpdateHistory(double? cpuTemp, double? gpuTemp)
    {
        _cpuHistory.Enqueue(cpuTemp);
        _gpuHistory.Enqueue(gpuTemp);
        while (_cpuHistory.Count > MaxHistoryPoints) _cpuHistory.Dequeue();
        while (_gpuHistory.Count > MaxHistoryPoints) _gpuHistory.Dequeue();
    }

    private void UpdateUi(TelemetrySnapshot s, GuardDecision d)
    {
        CpuTempText.Text = s.CpuTempC.HasValue ? $"{s.CpuTempC.Value:F1}" : "--.-";
        CpuPowerText.Text = s.CpuPackagePowerW.HasValue ? $"{s.CpuPackagePowerW.Value:F1} W" : "-- W";
        CpuLoadText.Text = s.CpuLoadPercent.HasValue ? $"{s.CpuLoadPercent.Value:F0}%" : "--%";
        Cap45Badge.Visibility = s.IsCpuPowerCapped45W ? Visibility.Visible : Visibility.Collapsed;

        if (s.GpuTempC.HasValue)
        {
            GpuTempText.Text = $"{s.GpuTempC.Value:F0}°C";
            GpuDetailText.Text = $"  •  {(s.GpuPowerW.HasValue ? $"{s.GpuPowerW.Value:F1} W" : "-- W")}";
        }
        else
        {
            GpuTempText.Text = s.GpuState == GpuState.D3ColdOrSleeping ? "UYKU" : "--";
            GpuDetailText.Text = s.GpuState == GpuState.D3ColdOrSleeping ? "  •  0 W (D3)" : "";
        }

        PowerModeText.Text = s.IsOnAcPower
            ? $"PRİZDE  {s.BatteryPercent?.ToString() ?? "--"}%{(_chargeLimiter.IsActive ? "  •  ŞARJ DURDU" : _chargeLimitFaulted ? "  •  ŞARJ HATASI" : "")}"
            : s.BatteryDischargeW.HasValue
                ? $"PİLDE  {s.BatteryPercent?.ToString() ?? "--"}%  •  {s.BatteryDischargeW.Value:F0}W"
                : $"PİLDE  {s.BatteryPercent?.ToString() ?? "--"}%";

        var idleTs = TimeSpan.FromSeconds(s.IdleSeconds);
        int idleLimitMin = s.IsOnAcPower ? _config.IdleHibernateAcMinutes : _config.IdleHibernateBatteryMinutes;
        IdleText.Text = $"Boşta {idleTs:mm\\:ss}";
        IdleLimitText.Text = _config.StayAwakeBypass ? "  (Bypass AÇIK)" : $" / {idleLimitMin} dk";

        if (IdleProgressFill.Parent is FrameworkElement parent && parent.ActualWidth > 0)
        {
            double ratio = _config.StayAwakeBypass || !_config.EnableIdleLidGuard
                ? 0
                : Math.Clamp(s.IdleSeconds / (idleLimitMin * 60.0), 0.0, 1.0);
            IdleProgressFill.Width = parent.ActualWidth * ratio;
        }

        SourceText.Text = s.ActiveSource;
        if (_fanController.IsMaxFanActive)
        {
            FanRpmText.Text = s.CpuFanRpm.HasValue || s.GpuFanRpm.HasValue
                ? $"MAX FAN (Oto) • {(s.CpuFanRpm.HasValue ? $"{s.CpuFanRpm}" : "--")} / {(s.GpuFanRpm.HasValue ? $"{s.GpuFanRpm}" : "--")} RPM"
                : "MAX FAN (Oto)";
            FanRpmText.Foreground = BrushFromHex("#D97706");
        }
        else if (_fanController.ActiveLevel > 0)
        {
            FanRpmText.Text = s.CpuFanRpm.HasValue && s.GpuFanRpm.HasValue
                ? $"AKILLI FAN • {s.CpuFanRpm} / {s.GpuFanRpm} RPM"
                : $"AKILLI FAN • {_fanController.ActiveLevel * 100} RPM";
            FanRpmText.Foreground = BrushFromHex("#3F424A");
        }
        else
        {
            FanRpmText.Text = s.CpuFanRpm.HasValue || s.GpuFanRpm.HasValue
                ? $"{(s.CpuFanRpm.HasValue ? $"{s.CpuFanRpm}" : "--")} / {(s.GpuFanRpm.HasValue ? $"{s.GpuFanRpm}" : "--")} RPM"
                : "BIOS Otomatik";
            FanRpmText.Foreground = BrushFromHex("#3F424A");
        }

        MitigationText.Text = _power.IsBoostCapped
            ? (_config.UsePerfBoostModeDisable
                ? $"AKTİF (Max {_config.CriticalMaxProcessorStatePercent}% + Boost kapalı)"
                : $"AKTİF (Max {_config.CriticalMaxProcessorStatePercent}%)")
            : "Pasif (Normal)";
        MitigationText.Foreground = _power.IsBoostCapped ? BrushFromHex("#FBBF24") : BrushFromHex("#34D399");

        var holders = s.GpuState == GpuState.Active
            ? _gpuWakeAudit.GetSuspectHoldersThrottled(s.Timestamp, allowQuery: IsVisible && WindowState != WindowState.Minimized)
            : [];
        string? extraHolderNote = holders.Count > 0 ? $"dGPU handle: {string.Join(", ", holders)}" : null;
        string? combinedNote = !string.IsNullOrWhiteSpace(s.DiagnosticNote) && extraHolderNote is not null
            ? $"{s.DiagnosticNote} • {extraHolderNote}"
            : s.DiagnosticNote ?? extraHolderNote;

        if (!string.IsNullOrWhiteSpace(combinedNote))
        {
            DiagnosticText.Text = combinedNote;
            DiagnosticText.Visibility = Visibility.Visible;
        }
        else
        {
            DiagnosticText.Visibility = Visibility.Collapsed;
        }

        (string label, string bgHex, string borderHex, string dotHex, string textHex, System.Drawing.Color trayColor) = d.State switch
        {
            GuardState.Warning => ("UYARI", "#2B1F0A", "#92400E", "#FBBF24", "#FDE68A", System.Drawing.Color.FromArgb(251, 191, 36)),
            GuardState.Critical => ("KRİTİK", "#321114", "#991B1B", "#EF4444", "#FECACA", System.Drawing.Color.FromArgb(239, 68, 68)),
            GuardState.EmergencyCountdown or GuardState.EmergencyTriggered => ("ACİL HIBERNATE", "#DC2626", "#EF4444", "#EF4444", "#FFFFFF", System.Drawing.Color.FromArgb(239, 68, 68)),
            GuardState.SensorDegraded => ("SENSÖR UYARI", "#2B1F0A", "#92400E", "#FBBF24", "#FDE68A", System.Drawing.Color.FromArgb(148, 163, 184)),
            _ => ("NORMAL", "#0F261D", "#1F5741", "#34D399", "#6EE7B7", System.Drawing.Color.FromArgb(52, 211, 153))
        };

        StateBadgeText.Text = label;
        StateBadgeText.Foreground = BrushFromHex(textHex);
        StateBadge.Background = BrushFromHex(bgHex);
        StateBadge.BorderBrush = BrushFromHex(borderHex);
        StateDot.Fill = BrushFromHex(dotHex);

        int? roundedTemp = s.CpuTempC.HasValue ? (int)Math.Round(s.CpuTempC.Value) : null;
        UpdateTrayIcon(roundedTemp, trayColor);

        string maxBattPart = _sessionStats.MaxBatteryDischargeW.HasValue
            ? $"  •  Max Pil {_sessionStats.MaxBatteryDischargeW.Value:F0}W"
            : "";
        PeakSummaryText.Text =
            $"ZİRVE  Max CPU {(_sessionStats.MaxCpuTempC.HasValue ? $"{_sessionStats.MaxCpuTempC.Value:F1}°C" : "--°C")}" +
            $"  •  Max {(_sessionStats.MaxCpuPowerW.HasValue ? $"{_sessionStats.MaxCpuPowerW.Value:F1} W" : "-- W")}" +
            $"  •  Max GPU {(_sessionStats.MaxGpuTempC.HasValue ? $"{_sessionStats.MaxGpuTempC.Value:F0}°C" : "--°C")}" +
            maxBattPart +
            $"  •  Kritik: {_sessionStats.CriticalHitCount}";

        string gpuTip = s.GpuTempC.HasValue ? $" GPU:{s.GpuTempC.Value:F0}°C" : s.GpuState == GpuState.D3ColdOrSleeping ? " GPU:D3" : "";
        string pwrTip = !s.IsOnAcPower && s.BatteryDischargeW.HasValue ? $" {s.BatteryDischargeW.Value:F0}W" : "";
        string trayTip = $"VictusHallGuard [{label}] CPU:{(s.CpuTempC.HasValue ? $"{s.CpuTempC.Value:F0}°C" : "--")}{gpuTip}{pwrTip}";
        _trayIcon.Text = trayTip.Length > 63 ? trayTip[..63] : trayTip;

        DrawArcGauge(s.CpuTempC);
        RedrawChart();
        if (_floatingWidget is { IsVisible: true })
        {
            _floatingWidget.UpdateTelemetry(s, d);
        }
    }

    private void UpdateTopCpuStrip(IReadOnlyList<GroupedCpuProcessInfo> items)
    {
        TopCpuPanel.Children.Clear();
        if (items.Count == 0)
        {
            TopCpuPanel.Children.Add(new TextBlock
            {
                Text = "Sakin (yüksek CPU kullanımı yok)",
                FontFamily = (System.Windows.Media.FontFamily)FindResource("FontMono"),
                FontSize = 11,
                Foreground = BrushFromHex("#7A8394"),
                VerticalAlignment = VerticalAlignment.Center
            });
            return;
        }

        foreach (var item in items)
        {
            var pill = new Border
            {
                Background = BrushFromHex("#1F242C"),
                BorderBrush = BrushFromHex("#2A303B"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(8, 2, item.SinglePid.HasValue ? 4 : 8, 2),
                Margin = new Thickness(0, 0, 8, 0)
            };

            string label = item.Count > 1
                ? $"{item.Name} ×{item.Count}  {item.TotalCpuPercent:F0}%"
                : $"{item.Name}  {item.TotalCpuPercent:F0}%";

            var row = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new TextBlock
            {
                Text = label,
                FontFamily = (System.Windows.Media.FontFamily)FindResource("FontMono"),
                FontSize = 11,
                Foreground = item.TotalCpuPercent >= 25 ? BrushFromHex("#FDE68A") : BrushFromHex("#C0C7D2"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, item.SinglePid.HasValue ? 6 : 0, 0)
            });

            if (item.SinglePid is int pid)
            {
                var killBtn = new System.Windows.Controls.Button
                {
                    Content = "✕",
                    ToolTip = $"{item.Name} (PID {pid}) uygulamasını kapat",
                    FontSize = 10,
                    Width = 18,
                    Height = 18,
                    Padding = new Thickness(0),
                    Background = System.Windows.Media.Brushes.Transparent,
                    Foreground = BrushFromHex("#9CA3AF"),
                    BorderThickness = new Thickness(0),
                    Cursor = System.Windows.Input.Cursors.Hand
                };

                string procName = item.Name;
                killBtn.Click += (_, _) =>
                {
                    bool ok = _topCpu.TryTerminateProcess(pid, procName, out string msg);
                    AppendEvent(ok ? "WARN" : "INFO", "Process", msg, _lastCpuTemp, null, null, _engine.CurrentState);
                    UpdateTopCpuStrip(_topCpu.SampleTopGrouped(3));
                };

                row.Children.Add(killBtn);
            }

            pill.Child = row;
            TopCpuPanel.Children.Add(pill);
        }
    }

    private static SolidColorBrush BrushFromHex(string hex) =>
        new((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));

    /// <summary>
    /// Draws a calibrated 240-degree Braun-style physical thermal dial (30°C to 100°C).
    /// </summary>
    private void DrawArcGauge(double? cpuTempC)
    {
        ArcGaugeCanvas.Children.Clear();
        const double cx = 70, cy = 68, r = 54;
        const double startDeg = 150.0; // bottom-left
        const double sweepDeg = 240.0; // clockwise to bottom-right (390°)
        const double minT = 30.0, maxT = 100.0;

        double TempToDeg(double t) => startDeg + ((Math.Clamp(t, minT, maxT) - minT) / (maxT - minT)) * sweepDeg;

        // Base track
        ArcGaugeCanvas.Children.Add(CreateArcPath(cx, cy, r, startDeg, startDeg + sweepDeg, "#242A34", 7));

        // Red danger zone arc (90°C..100°C)
        ArcGaugeCanvas.Children.Add(CreateArcPath(cx, cy, r, TempToDeg(_config.CriticalTempC), startDeg + sweepDeg, "#5C191E", 7));

        // Active value arc
        if (cpuTempC.HasValue)
        {
            double endDeg = TempToDeg(cpuTempC.Value);
            string activeColor = cpuTempC.Value >= _config.CriticalTempC ? "#EF4444"
                : cpuTempC.Value >= _config.WarningTempC ? "#FBBF24" : "#F3F5F8";

            if (endDeg > startDeg + 0.5)
            {
                ArcGaugeCanvas.Children.Add(CreateArcPath(cx, cy, r, startDeg, endDeg, activeColor, 7));
            }

            // Precision needle dot at tip
            double rad = endDeg * Math.PI / 180.0;
            var tip = new Ellipse { Width = 10, Height = 10, Fill = BrushFromHex(activeColor), Stroke = BrushFromHex("#16191E"), StrokeThickness = 2 };
            Canvas.SetLeft(tip, cx + r * Math.Cos(rad) - 5);
            Canvas.SetTop(tip, cy + r * Math.Sin(rad) - 5);
            ArcGaugeCanvas.Children.Add(tip);
        }

        // Center calibration label
        var centerLbl = new TextBlock
        {
            Text = "TJMAX 100°",
            FontFamily = (System.Windows.Media.FontFamily)FindResource("FontMono"),
            FontSize = 9,
            Foreground = BrushFromHex("#71757F"),
            Width = 80,
            TextAlignment = TextAlignment.Center
        };
        Canvas.SetLeft(centerLbl, cx - 40);
        Canvas.SetTop(centerLbl, cy + 16);
        ArcGaugeCanvas.Children.Add(centerLbl);

        // Min / Max scale marks
        AddDialLabel("30°", 12, 104);
        AddDialLabel("100°", 104, 104);
    }

    private void AddDialLabel(string text, double left, double top)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontFamily = (System.Windows.Media.FontFamily)FindResource("FontMono"),
            FontSize = 9.5,
            Foreground = BrushFromHex("#71757F")
        };
        Canvas.SetLeft(tb, left);
        Canvas.SetTop(tb, top);
        ArcGaugeCanvas.Children.Add(tb);
    }

    private static Path CreateArcPath(double cx, double cy, double r, double startDeg, double endDeg, string hexColor, double thickness)
    {
        double startRad = startDeg * Math.PI / 180.0;
        double endRad = endDeg * Math.PI / 180.0;

        var startPt = new System.Windows.Point(cx + r * Math.Cos(startRad), cy + r * Math.Sin(startRad));
        var endPt = new System.Windows.Point(cx + r * Math.Cos(endRad), cy + r * Math.Sin(endRad));
        bool isLargeArc = (endDeg - startDeg) > 180.0;

        var figure = new PathFigure { StartPoint = startPt, IsClosed = false };
        figure.Segments.Add(new ArcSegment
        {
            Point = endPt,
            Size = new System.Windows.Size(r, r),
            SweepDirection = SweepDirection.Clockwise,
            IsLargeArc = isLargeArc
        });

        var geo = new PathGeometry();
        geo.Figures.Add(figure);

        return new Path
        {
            Data = geo,
            Stroke = BrushFromHex(hexColor),
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
    }

    private void UpdateTrayIcon(int? roundedTempC, System.Drawing.Color color)
    {
        if (_trayIcon is null) return;
        if (_lastTrayColor == color && _lastTrayRoundedTemp == roundedTempC) return;

        _lastTrayColor = color;
        _lastTrayRoundedTemp = roundedTempC;

        using var bmp = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(System.Drawing.Color.Transparent);
            if (roundedTempC.HasValue)
            {
                g.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
                string text = Math.Clamp(roundedTempC.Value, 0, 99).ToString(CultureInfo.InvariantCulture);
                using var font = new Font("Segoe UI", 8.5f, System.Drawing.FontStyle.Bold, GraphicsUnit.Point);
                using var brush = new SolidBrush(color);
                var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(text, font, brush, new RectangleF(-1, 0, 18, 17), sf);
            }
            else
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using var brush = new SolidBrush(color);
                g.FillEllipse(brush, 2, 2, 12, 12);
            }
        }

        nint newHandle = bmp.GetHicon();
        using (var tempIcon = System.Drawing.Icon.FromHandle(newHandle))
        {
            var oldIcon = _trayIcon.Icon;
            _trayIcon.Icon = (System.Drawing.Icon)tempIcon.Clone();
            oldIcon?.Dispose();
        }

        DestroyIcon(newHandle);
    }

    private void TempChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RedrawChart();

    private void RedrawChart()
    {
        TempChartCanvas.Children.Clear();
        double w = TempChartCanvas.ActualWidth;
        double h = TempChartCanvas.ActualHeight;
        if (w < 40 || h < 40) return;

        const double minT = 30.0;
        const double maxT = 105.0;
        const double padLeft = 38.0;
        const double padRight = 12.0;
        const double padTop = 10.0;
        const double padBottom = 10.0;
        double plotW = w - padLeft - padRight;
        double plotH = h - padTop - padBottom;

        double MapY(double t) => padTop + plotH - ((Math.Clamp(t, minT, maxT) - minT) / (maxT - minT)) * plotH;

        // Vertical millimeter guide ticks (every 20s)
        for (int i = 1; i < 6; i++)
        {
            double x = padLeft + (plotW * i / 6.0);
            TempChartCanvas.Children.Add(new Line
            {
                X1 = x, X2 = x, Y1 = padTop, Y2 = padTop + plotH,
                Stroke = BrushFromHex("#1A1F27"), StrokeThickness = 1
            });
        }

        // Horizontal millimeter gridlines
        double[] gridTemps = [40, 60, _config.WarningTempC, _config.CriticalTempC, _config.EmergencyTempC];
        foreach (double gt in gridTemps)
        {
            double y = MapY(gt);
            bool isCrit = Math.Abs(gt - _config.CriticalTempC) < 0.1;
            bool isEmer = Math.Abs(gt - _config.EmergencyTempC) < 0.1;

            TempChartCanvas.Children.Add(new Line
            {
                X1 = padLeft,
                X2 = w - padRight,
                Y1 = y,
                Y2 = y,
                Stroke = isEmer ? BrushFromHex("#7F1D1D") : isCrit ? BrushFromHex("#991B1B") : BrushFromHex("#1D222B"),
                StrokeThickness = 1,
                StrokeDashArray = isCrit || isEmer ? new DoubleCollection { 4, 3 } : null
            });

            var lbl = new TextBlock
            {
                Text = $"{gt:F0}°",
                FontFamily = (System.Windows.Media.FontFamily)FindResource("FontMono"),
                FontSize = 9.5,
                Foreground = isCrit || isEmer ? BrushFromHex("#EF4444") : BrushFromHex("#5B6475")
            };
            Canvas.SetLeft(lbl, 8);
            Canvas.SetTop(lbl, y - 7);
            TempChartCanvas.Children.Add(lbl);
        }

        // GPU cobalt dashed line
        DrawSeries(_gpuHistory, padLeft, plotW, MapY, System.Windows.Media.Color.FromRgb(96, 165, 250), dashed: true, fillArea: false, baselineY: padTop + plotH);

        // CPU crisp off-white line with subtle tint fill
        DrawSeries(_cpuHistory, padLeft, plotW, MapY, System.Windows.Media.Color.FromRgb(243, 245, 248), dashed: false, fillArea: true, baselineY: padTop + plotH);
    }

    private void DrawSeries(Queue<double?> series, double padLeft, double plotW, Func<double, double> mapY, System.Windows.Media.Color color, bool dashed, bool fillArea, double baselineY)
    {
        var arr = series.ToArray();
        if (arr.Length < 2) return;

        var points = new PointCollection();
        double step = plotW / Math.Max(1, MaxHistoryPoints - 1);
        int startOffset = MaxHistoryPoints - arr.Length;

        for (int i = 0; i < arr.Length; i++)
        {
            if (arr[i].HasValue)
            {
                points.Add(new System.Windows.Point(padLeft + (startOffset + i) * step, mapY(arr[i]!.Value)));
            }
        }

        if (points.Count < 2) return;

        if (fillArea)
        {
            var areaPts = new PointCollection(points)
            {
                new System.Windows.Point(points[^1].X, baselineY),
                new System.Windows.Point(points[0].X, baselineY)
            };

            var areaBrush = new LinearGradientBrush(
                System.Windows.Media.Color.FromArgb(26, color.R, color.G, color.B),
                System.Windows.Media.Color.FromArgb(0, color.R, color.G, color.B),
                90);

            TempChartCanvas.Children.Add(new Polygon { Points = areaPts, Fill = areaBrush });
        }

        TempChartCanvas.Children.Add(new Polyline
        {
            Points = points,
            Stroke = new SolidColorBrush(color),
            StrokeThickness = dashed ? 1.5 : 2.1,
            StrokeDashArray = dashed ? new DoubleCollection { 4, 3 } : null
        });

        var last = points[^1];
        var dot = new Ellipse { Width = 6, Height = 6, Fill = new SolidColorBrush(color) };
        Canvas.SetLeft(dot, last.X - 3);
        Canvas.SetTop(dot, last.Y - 3);
        TempChartCanvas.Children.Add(dot);
    }

    private void Nav_Changed(object sender, RoutedEventArgs e)
    {
        if (LiveView is null || BatteryPage is null || LogsView is null || SettingsView is null) return;
        LiveView.Visibility = NavLive.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        BatteryPage.Visibility = NavBattery.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (BatteryPage.Visibility == Visibility.Visible)
        {
            BatteryPage.RefreshIfStale();
        }

        LogsView.Visibility = NavLogs.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LoadConfigToUi()
    {
        WarningTempBox.Text = _config.WarningTempC.ToString(CultureInfo.InvariantCulture);
        CriticalTempBox.Text = _config.CriticalTempC.ToString(CultureInfo.InvariantCulture);
        EmergencyTempBox.Text = _config.EmergencyTempC.ToString(CultureInfo.InvariantCulture);
        IdleBattBox.Text = _config.IdleHibernateBatteryMinutes.ToString(CultureInfo.InvariantCulture);
        IdleAcBox.Text = _config.IdleHibernateAcMinutes.ToString(CultureInfo.InvariantCulture);
        LowBattBox.Text = _config.LowBatteryHibernatePercent.ToString(CultureInfo.InvariantCulture);
        BoostCapCheck.IsChecked = _config.EnableBoostCapOnCritical;
        BatteryCoolCheck.IsChecked = _config.CapBoostOnBattery;
        PerfBoostDisableCheck.IsChecked = _config.UsePerfBoostModeDisable;
        SmartFanCheck.IsChecked = _config.EnableSmartFan;
        AutoMaxFanCheck.IsChecked = _config.EnableAutoMaxFan;
        AutoHibernateCheck.IsChecked = _config.AutoHibernateOnEmergency;
        IdleGuardCheck.IsChecked = _config.EnableIdleLidGuard;
        AudioAlertCheck.IsChecked = _config.EnableCriticalAudioAlert;
        HotkeysCheck.IsChecked = _config.EnableGlobalHotkeys;
        FloatingWidgetCheck.IsChecked = _config.ShowFloatingWidget;
        DesktopShortcutCheck.IsChecked = _integration.HasDesktopShortcut();
        StartMenuShortcutCheck.IsChecked = _integration.HasStartMenuShortcut();
        StartupTaskCheck.IsChecked = _integration.IsStartupTaskRegistered();
        UpdateBypassButtonUi();
    }

    private void UpdateChargeLimitUi() => BatteryPage.ShowLimit(
        !_config.EnableChargeLimit ? ChargeLimitStatus.Off
        : _chargeLimitFaulted ? ChargeLimitStatus.Faulted
        : _chargeLimiter.FullChargeRequested ? ChargeLimitStatus.ChargingToFull
        : _chargeLimiter.IsActive ? ChargeLimitStatus.Stopped
        : ChargeLimitStatus.Waiting);

    private void OnChargeLimitToggled(bool enabled)
    {
        _config.EnableChargeLimit = enabled;
        _config.Save();
        _chargeLimitFaulted = false;
        UpdateChargeLimitUi();
        AppendEvent("INFO", "Config", $"Pil koruma (%{HpChargeLimiter.StopPercent} şarj sınırı): {(enabled ? "AÇIK" : "KAPALI")}", null, null, null, _engine.CurrentState);
    }

    private void OnFullChargeToggled()
    {
        _chargeLimiter.FullChargeRequested = !_chargeLimiter.FullChargeRequested;
        UpdateChargeLimitUi();
        AppendEvent("INFO", "Battery", _chargeLimiter.FullChargeRequested ? "Pil bir kez %100'e kadar doldurulacak." : "Tam şarj iptal edildi.", null, null, null, _engine.CurrentState);
    }

    private void UpdateBypassButtonUi()
    {
        BypassButton.Content = _config.StayAwakeBypass ? "Oturumu Açık Tut: AÇIK" : "Oturumu Açık Tut: KAPALI";
        BypassButton.Background = _config.StayAwakeBypass ? BrushFromHex("#7F1D1D") : BrushFromHex("#16191E");
        BypassButton.Foreground = _config.StayAwakeBypass ? BrushFromHex("#FEE2E2") : BrushFromHex("#F3F5F8");
        BypassButton.BorderBrush = _config.StayAwakeBypass ? BrushFromHex("#EF4444") : BrushFromHex("#2A303B");
    }

    private void AppendEvent(string sev, string cat, string msg, double? cpuT, double? cpuW, double? gpuT, GuardState state)
    {
        var rec = new GuardEventRecord(DateTimeOffset.Now, sev, cat, msg, cpuT, cpuW, gpuT, state);
        _logger.Log(rec);

        string line = $"{rec.Timestamp:HH:mm:ss}  [{sev}]  {msg}";
        EventLogList.Items.Insert(0, line);
        while (EventLogList.Items.Count > 100)
        {
            EventLogList.Items.RemoveAt(EventLogList.Items.Count - 1);
        }
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void CloseToTray_Click(object sender, RoutedEventArgs e) => Close();
    private void HibernateNow_Click(object sender, RoutedEventArgs e) => TriggerSafeHibernate();
    private void TurnOffMonitor_Click(object sender, RoutedEventArgs e) => _power.TurnOffMonitor();
    private void ToggleWidget_Click(object sender, RoutedEventArgs e) => SetFloatingWidgetVisible(!_config.ShowFloatingWidget);

    private void SetFloatingWidgetVisible(bool visible, bool saveConfig = true)
    {
        _config.ShowFloatingWidget = visible;
        if (saveConfig)
        {
            _config.Save();
        }

        if (FloatingWidgetCheck is not null)
        {
            FloatingWidgetCheck.IsChecked = visible;
        }

        if (_trayWidgetItem is not null)
        {
            _trayWidgetItem.Checked = visible;
        }

        if (visible)
        {
            if (_floatingWidget is null)
            {
                _floatingWidget = new FloatingWidgetWindow(
                    topmost: _config.WidgetTopmost,
                    savedLeft: _config.WidgetLeft,
                    savedTop: _config.WidgetTop,
                    onOpenMain: ShowFromTray,
                    onHibernate: TriggerQuickHotkeyHibernate,
                    onHide: () => SetFloatingWidgetVisible(false),
                    onTopmostChanged: isTop =>
                    {
                        _config.WidgetTopmost = isTop;
                        _config.Save();
                    },
                    onPositionChanged: (left, top) =>
                    {
                        _config.WidgetLeft = left;
                        _config.WidgetTop = top;
                        _config.Save();
                    },
                    background: new BackgroundListActions(
                        Close: CloseBackgroundItemsAsync,
                        HideApp: key =>
                        {
                            _config.HiddenBackgroundApps.Add(key);
                            _config.Save();
                            _ = RefreshBackgroundAppsAsync();
                        },
                        RestoreHidden: () =>
                        {
                            _config.HiddenBackgroundApps.Clear();
                            _config.Save();
                            _ = RefreshBackgroundAppsAsync();
                        }));
            }

            _floatingWidget.Show();
        }
        else
        {
            _floatingWidget?.Hide();
        }
    }

    /// <summary>Scans off the UI thread, so a slow scan can never delay thermal protection.</summary>
    private async Task RefreshBackgroundAppsAsync()
    {
        if (_backgroundScanRunning || _backgroundScanFaulted || _floatingWidget is not { IsVisible: true })
        {
            return;
        }

        _backgroundScanRunning = true;
        try
        {
            var seen = _config.SeenWindowApps.ToHashSet();
            var scan = await Task.Run(() => _backgroundApps.Scan(seen, DateTimeOffset.UtcNow));
            if (_isExiting) return;

            if (scan.LearnedKeys.Count > 0)
            {
                _config.SeenWindowApps.AddRange(scan.LearnedKeys);
                _config.Save();
            }

            var visible = scan.Items.Where(i => i.AppKey is null || !_config.HiddenBackgroundApps.Contains(i.AppKey)).ToList();
            _floatingWidget?.UpdateBackgroundItems(visible, _config.HiddenBackgroundApps.Count > 0);
        }
        catch (Exception ex)
        {
            // This list is a convenience: turn it off rather than let it disturb the guard.
            _backgroundScanFaulted = true;
            AppendEvent("WARN", "Process", $"Arka plan listesi durduruldu: {ex.Message}", _lastCpuTemp, null, null, _engine.CurrentState);
        }
        finally
        {
            _backgroundScanRunning = false;
        }
    }

    private async Task<string> CloseBackgroundItemsAsync(IReadOnlyList<BackgroundItem> items)
    {
        var messages = new List<string>();
        foreach (var item in items)
        {
            var (ok, message) = await Task.Run(() => (BackgroundAppService.Close(item, out string text), text));
            if (_isExiting) return "";
            if (ok) message += $" {item.MemoryBytes / (1024 * 1024)} MB kullanıyordu.";
            AppendEvent(ok ? "WARN" : "INFO", "Process", message, _lastCpuTemp, null, null, _engine.CurrentState);
            messages.Add(message);
        }

        await RefreshBackgroundAppsAsync();
        return string.Join(Environment.NewLine, messages);
    }

    private void TriggerQuickHotkeyHibernate()
    {
        if (!_countdownOpen)
        {
            ShowEmergencyCountdown(EmergencyReason.IdleUnattendedLidGuard, isDryRun: false, cpuTemp: _lastCpuTemp, overrideSeconds: 5);
        }
    }

    private void ResetPeaks_Click(object sender, RoutedEventArgs e)
    {
        _sessionStats.Reset();
        PeakSummaryText.Text = "ZİRVE  Max CPU --°C  •  Max -- W  •  Max GPU --°C  •  Kritik: 0";
        AppendEvent("INFO", "Stats", "Oturum zirve istatistikleri sıfırlandı.", null, null, null, _engine.CurrentState);
    }

    private void ToggleBypass_Click(object sender, RoutedEventArgs e)
    {
        _config.StayAwakeBypass = !_config.StayAwakeBypass;
        _config.Save();
        UpdateBypassButtonUi();
        AppendEvent("INFO", "Config", $"Oturumu Açık Tut (Bypass): {(_config.StayAwakeBypass ? "AÇIK" : "KAPALI")}", null, null, null, _engine.CurrentState);
    }

    private void DryRunTest_Click(object sender, RoutedEventArgs e)
    {
        if (!_countdownOpen)
        {
            ShowEmergencyCountdown(EmergencyReason.ThermalEmergency, isDryRun: true, cpuTemp: 96.5);
        }
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = _logger.LogDirectory, UseShellExecute = true });
        }
        catch
        {
            // Ignore shell open errors.
        }
    }

    private void DesktopShortcut_Click(object sender, RoutedEventArgs e)
    {
        bool enable = DesktopShortcutCheck.IsChecked == true;
        bool ok = _integration.SetDesktopShortcut(enable);
        DesktopShortcutCheck.IsChecked = _integration.HasDesktopShortcut();
        AppendEvent(ok ? "INFO" : "WARN", "Integration",
            ok ? (enable ? "Masaüstü kısayolu oluşturuldu." : "Masaüstü kısayolu kaldırıldı.") : "Masaüstü kısayolu güncellenemedi.",
            null, null, null, _engine.CurrentState);
    }

    private void StartMenuShortcut_Click(object sender, RoutedEventArgs e)
    {
        bool enable = StartMenuShortcutCheck.IsChecked == true;
        bool ok = _integration.SetStartMenuShortcut(enable);
        StartMenuShortcutCheck.IsChecked = _integration.HasStartMenuShortcut();
        AppendEvent(ok ? "INFO" : "WARN", "Integration",
            ok ? (enable ? "Başlat Menüsü kısayolu eklendi." : "Başlat Menüsü kısayolu kaldırıldı.") : "Başlat Menüsü kısayolu güncellenemedi.",
            null, null, null, _engine.CurrentState);
    }

    private void StartupTask_Click(object sender, RoutedEventArgs e)
    {
        bool enable = StartupTaskCheck.IsChecked == true;
        bool ok = _integration.SetStartupTask(enable);
        StartupTaskCheck.IsChecked = _integration.IsStartupTaskRegistered();
        AppendEvent(ok ? "INFO" : "WARN", "Integration",
            ok ? (enable ? "Windows açılışında otomatik başlatma açıldı." : "Windows açılışında otomatik başlatma kapatıldı.")
               : "Başlangıç görevi değiştirilemedi (Yönetici yetkisi gerekir).",
            null, null, null, _engine.CurrentState);
    }

    private void SaveConfig_Click(object sender, RoutedEventArgs e)
    {
        if (double.TryParse(WarningTempBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var w)) _config.WarningTempC = w;
        if (double.TryParse(CriticalTempBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var c)) _config.CriticalTempC = c;
        if (double.TryParse(EmergencyTempBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var em)) _config.EmergencyTempC = em;
        if (int.TryParse(IdleBattBox.Text, out var ib)) _config.IdleHibernateBatteryMinutes = ib;
        if (int.TryParse(IdleAcBox.Text, out var ia)) _config.IdleHibernateAcMinutes = ia;
        if (int.TryParse(LowBattBox.Text, out var lb)) _config.LowBatteryHibernatePercent = lb;

        _config.EnableBoostCapOnCritical = BoostCapCheck.IsChecked == true;
        _config.CapBoostOnBattery = BatteryCoolCheck.IsChecked == true;
        _config.UsePerfBoostModeDisable = PerfBoostDisableCheck.IsChecked == true;
        _config.EnableSmartFan = SmartFanCheck.IsChecked == true;
        _config.EnableAutoMaxFan = AutoMaxFanCheck.IsChecked == true;
        _config.AutoHibernateOnEmergency = AutoHibernateCheck.IsChecked == true;
        _config.EnableIdleLidGuard = IdleGuardCheck.IsChecked == true;
        _config.EnableCriticalAudioAlert = AudioAlertCheck.IsChecked == true;
        _config.EnableGlobalHotkeys = HotkeysCheck.IsChecked == true;
        bool wantWidget = FloatingWidgetCheck.IsChecked == true;

        _config.Save();
        _hotkeys.SetEnabled(_config.EnableGlobalHotkeys);
        SetFloatingWidgetVisible(wantWidget, saveConfig: false);
        LoadConfigToUi();
        DrawArcGauge(_lastCpuTemp);
        RedrawChart();
        AppendEvent("INFO", "Config", $"Ayarlar kaydedildi (Uyarı={_config.WarningTempC}°C, Kritik={_config.CriticalTempC}°C, Acil={_config.EmergencyTempC}°C).", null, null, null, _engine.CurrentState);
    }

    private void ShowFromTray()
    {
        Dispatcher.Invoke(() =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        });
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_isExiting)
        {
            e.Cancel = true;
            Hide();
            _trayIcon.ShowBalloonTip(2000, "VictusHallGuard", "Arka planda korumaya devam ediyor. Tamamen çıkmak için tepsi ikonuna sağ tıklayın.", ToolTipIcon.Info);
            return;
        }

        base.OnClosing(e);
    }

    private void ExitApplication()
    {
        ShutdownCleanly();
        System.Windows.Application.Current.Shutdown();
    }

    public void ShutdownCleanly()
    {
        if (_isExiting) return;
        _isExiting = true;

        _pollTimer.Stop();
        _floatingWidget?.Close();
        _floatingWidget = null;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _hotkeys.Dispose();
        _fanController.Dispose();
        _chargeLimiter.Dispose();
        SaveChargeRestoreFlag();
        _power.Dispose();
        _telemetry.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Icon?.Dispose();
        _trayIcon.Dispose();
    }
}
