using System.IO;
using System.Text.Json;

namespace VictusHallGuard.Models;

public enum GuardState
{
    Normal,
    Warning,
    Critical,
    EmergencyCountdown,
    EmergencyTriggered,
    SensorDegraded
}

public enum SensorHealth
{
    Healthy,
    Degraded,
    Unavailable
}

public enum GpuState
{
    Active,
    D3ColdOrSleeping,
    Unavailable
}

public enum EmergencyReason
{
    None,
    ThermalEmergency,
    IdleUnattendedLidGuard,
    LowBatteryGuard
}

public sealed class AppConfig
{
    public double WarningTempC { get; set; } = 82.0;
    public double WarningRecoveryTempC { get; set; } = 78.0;
    public int WarningTriggerSeconds { get; set; } = 5;
    public int WarningRecoverySeconds { get; set; } = 10;

    public double CriticalTempC { get; set; } = 90.0;
    public double CriticalRecoveryTempC { get; set; } = 84.0;
    public int CriticalTriggerSeconds { get; set; } = 5;
    public int CriticalRecoverySeconds { get; set; } = 15;

    public double EmergencyTempC { get; set; } = 95.0;
    public int EmergencyTriggerSeconds { get; set; } = 10;
    public int EmergencyCountdownSeconds { get; set; } = 30;
    public bool AutoHibernateOnEmergency { get; set; } = true;

    public int IdleHibernateBatteryMinutes { get; set; } = 10;
    public int IdleHibernateAcMinutes { get; set; } = 20;
    public bool EnableIdleLidGuard { get; set; } = true;
    public bool StayAwakeBypass { get; set; } = false;

    public int PollIntervalMs { get; set; } = 2000;
    public int ResumeGracePeriodSeconds { get; set; } = 15;
    public int SensorStaleTimeoutSeconds { get; set; } = 10;

    public bool EnableBoostCapOnCritical { get; set; } = true;
    public int CriticalMaxProcessorStatePercent { get; set; } = 99;

    // v2 features
    public bool CapBoostOnBattery { get; set; } = true;
    public bool UsePerfBoostModeDisable { get; set; } = true;
    public int LowBatteryHibernatePercent { get; set; } = 8;
    public bool EnableCriticalAudioAlert { get; set; } = true;
    public bool EnableGlobalHotkeys { get; set; } = true;

    // Opt-in automatic HP WMI Max Fan cooling
    public bool EnableAutoMaxFan { get; set; } = false;
    public double AutoMaxFanCpuTriggerTempC { get; set; } = 80.0;
    public double AutoMaxFanCpuRecoveryTempC { get; set; } = 68.0;
    public double AutoMaxFanGpuTriggerTempC { get; set; } = 70.0;
    public double AutoMaxFanGpuRecoveryTempC { get; set; } = 58.0;
    public int AutoMaxFanTriggerSeconds { get; set; } = 6;
    public int AutoMaxFanRecoverySeconds { get; set; } = 20;

    // Smart fan, on by default because BIOS Auto left the fans at 0 RPM at 74°C on 8BD4: holds about 70°C with the lowest speed that works; full speed stays as backup
    public bool EnableSmartFan { get; set; } = true;

    // Opt-in battery charge limit (stops at 80%, resumes at 75%)
    public bool EnableChargeLimit { get; set; } = false;
    /// <summary>Set while charging may be blocked, so the next launch can undo it after a crash.</summary>
    public bool ChargeLimitNeedsRestore { get; set; } = false;

    // Floating HUD widget
    public bool ShowFloatingWidget { get; set; } = false;
    public bool WidgetTopmost { get; set; } = true;
    public double? WidgetLeft { get; set; }
    public double? WidgetTop { get; set; }

    /// <summary>Apps that have shown a window, so they are recognized when they later run without one.</summary>
    public List<string> SeenWindowApps { get; set; } = [];
    /// <summary>Apps the user removed from the widget's background list.</summary>
    public List<string> HiddenBackgroundApps { get; set; } = [];

    public static string ConfigDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VictusHallGuard");

    public static string ConfigPath => Path.Combine(ConfigDirectory, "config.json");

    public static AppConfig LoadOrDefault()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var loaded = JsonSerializer.Deserialize<AppConfig>(json);
                if (loaded is not null)
                {
                    loaded.Clamp();
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to safe defaults if config is corrupted.
        }

        var defaults = new AppConfig();
        defaults.Clamp();
        return defaults;
    }

    public void Save()
    {
        Clamp();
        Directory.CreateDirectory(ConfigDirectory);
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        var tmp = ConfigPath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, ConfigPath, overwrite: true);
    }

    public void Clamp()
    {
        WarningTempC = Math.Clamp(WarningTempC, 60, 92);
        CriticalTempC = Math.Clamp(CriticalTempC, WarningTempC + 2, 96);
        EmergencyTempC = Math.Clamp(EmergencyTempC, CriticalTempC + 2, 100);
        WarningRecoveryTempC = Math.Clamp(WarningRecoveryTempC, 50, WarningTempC - 2);
        CriticalRecoveryTempC = Math.Clamp(CriticalRecoveryTempC, 60, CriticalTempC - 2);

        WarningTriggerSeconds = Math.Clamp(WarningTriggerSeconds, 2, 60);
        CriticalTriggerSeconds = Math.Clamp(CriticalTriggerSeconds, 2, 60);
        EmergencyTriggerSeconds = Math.Clamp(EmergencyTriggerSeconds, 4, 60);
        EmergencyCountdownSeconds = Math.Clamp(EmergencyCountdownSeconds, 10, 120);

        IdleHibernateBatteryMinutes = Math.Clamp(IdleHibernateBatteryMinutes, 2, 120);
        IdleHibernateAcMinutes = Math.Clamp(IdleHibernateAcMinutes, 5, 240);
        PollIntervalMs = Math.Clamp(PollIntervalMs, 1000, 5000);
        CriticalMaxProcessorStatePercent = Math.Clamp(CriticalMaxProcessorStatePercent, 70, 99);
        LowBatteryHibernatePercent = Math.Clamp(LowBatteryHibernatePercent, 5, 25);

        AutoMaxFanCpuTriggerTempC = Math.Clamp(AutoMaxFanCpuTriggerTempC, 65, 92);
        AutoMaxFanCpuRecoveryTempC = Math.Clamp(AutoMaxFanCpuRecoveryTempC, 50, AutoMaxFanCpuTriggerTempC - 4);
        AutoMaxFanGpuTriggerTempC = Math.Clamp(AutoMaxFanGpuTriggerTempC, 65, 88);
        AutoMaxFanGpuRecoveryTempC = Math.Clamp(AutoMaxFanGpuRecoveryTempC, 50, AutoMaxFanGpuTriggerTempC - 4);
        AutoMaxFanTriggerSeconds = Math.Clamp(AutoMaxFanTriggerSeconds, 2, 60);
        AutoMaxFanRecoverySeconds = Math.Clamp(AutoMaxFanRecoverySeconds, 5, 120);

        SeenWindowApps = (SeenWindowApps ?? []).TakeLast(500).ToList();
        HiddenBackgroundApps ??= [];
    }
}

public sealed record RawTelemetryReading(
    DateTimeOffset Timestamp,
    double? CpuTempC,
    double? CpuPackagePowerW,
    double? CpuClockMhz,
    double? CpuLoadPercent,
    double? GpuTempC,
    double? GpuPowerW,
    double? GpuLoadPercent,
    bool IsOnAcPower,
    int? BatteryPercent,
    double IdleSeconds,
    string SourceName,
    bool IsPawnIoInstalled,
    bool IsHwInfoActive,
    bool IsInResumeGracePeriod,
    int? CpuFanRpm = null,
    int? GpuFanRpm = null,
    double? BatteryDischargeW = null
);

public sealed record TelemetrySnapshot(
    DateTimeOffset Timestamp,
    double? CpuTempC,
    double? CpuPackagePowerW,
    double? CpuClockMhz,
    double? CpuLoadPercent,
    double? GpuTempC,
    double? GpuPowerW,
    double? GpuLoadPercent,
    GpuState GpuState,
    bool IsOnAcPower,
    int? BatteryPercent,
    double IdleSeconds,
    bool IsCpuPowerCapped45W,
    string ActiveSource,
    SensorHealth SensorHealth,
    bool IsPawnIoInstalled,
    bool IsHwInfoActive,
    bool IsInResumeGracePeriod,
    string? DiagnosticNote,
    int? CpuFanRpm = null,
    int? GpuFanRpm = null,
    double? BatteryDischargeW = null
);

public sealed record GuardDecision(
    GuardState State,
    EmergencyReason EmergencyReason,
    bool ShouldCapCpuBoost,
    bool ShouldShowEmergencyCountdown,
    bool ShouldHibernateNow,
    string StatusMessage,
    bool ShouldEnableMaxFan,
    int SmartFanLevel = 0
);

public sealed record GuardEventRecord(
    DateTimeOffset Timestamp,
    string Severity,
    string Category,
    string Message,
    double? CpuTempC,
    double? CpuPowerW,
    double? GpuTempC,
    GuardState State
);
