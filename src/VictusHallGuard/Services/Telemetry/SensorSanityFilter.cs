using VictusHallGuard.Models;

namespace VictusHallGuard.Services.Telemetry;

/// <summary>
/// Filters physically impossible sensor glitches (such as NVIDIA Optimus D3Cold
/// reporting 588W while asleep) and tracks sensor freshness so the UI never
/// shows a false-green Healthy state when CPU temperature cannot be read.
/// </summary>
public sealed class SensorSanityFilter
{
    public const double MinValidCpuTempC = 15.0;
    public const double MaxValidCpuTempC = 115.0;
    public const double MinValidCpuPowerW = 0.5;
    public const double MaxValidCpuPowerW = 120.0;

    public const double MinValidGpuTempC = 15.0;
    public const double MaxValidGpuTempC = 110.0;
    public const double MinValidGpuPowerW = 0.0;
    public const double MaxValidGpuPowerW = 175.0; // RTX 4060 Laptop max TGP is <=140W
    public const double MinValidBatteryDischargeW = 0.0;
    public const double MaxValidBatteryDischargeW = 150.0;

    private DateTimeOffset? _lastValidCpuTempAt;
    private int _consecutive45WCapSamples;

    public TelemetrySnapshot Process(RawTelemetryReading raw, int staleTimeoutSeconds)
    {
        var cpuTemp = ValidateRange(raw.CpuTempC, MinValidCpuTempC, MaxValidCpuTempC);
        var cpuPower = ValidateRange(raw.CpuPackagePowerW, MinValidCpuPowerW, MaxValidCpuPowerW);
        var cpuClock = ValidateRange(raw.CpuClockMhz, 200.0, 6500.0);
        var cpuLoad = ValidateRange(raw.CpuLoadPercent, 0.0, 100.0);

        var gpuTemp = ValidateRange(raw.GpuTempC, MinValidGpuTempC, MaxValidGpuTempC);
        var gpuPower = ValidateRange(raw.GpuPowerW, MinValidGpuPowerW, MaxValidGpuPowerW);
        var gpuLoad = ValidateRange(raw.GpuLoadPercent, 0.0, 100.0);
        var batteryDischargeW = ValidateRange(raw.BatteryDischargeW, MinValidBatteryDischargeW, MaxValidBatteryDischargeW);

        string? note = null;
        GpuState gpuState;

        if (raw.GpuPowerW.HasValue && gpuPower is null)
        {
            // Observed live on HP Victus 16 (8BD4): NVML can report ~588W glitches
            // both during D3Cold transitions and while stuck awake in D0 (75-83°C).
            // Discard only the impossible power sample; preserve valid temp/load.
            note = $"RTX 4060 güç anomalisi filtrelendi ({raw.GpuPowerW.Value:F1} W yoksayıldı).";
        }

        if (gpuTemp is null && gpuPower is null)
        {
            gpuState = raw.GpuTempC is null ? GpuState.D3ColdOrSleeping : GpuState.Unavailable;
        }
        else
        {
            gpuState = GpuState.Active;
        }

        SensorHealth health;
        if (cpuTemp.HasValue)
        {
            _lastValidCpuTempAt = raw.Timestamp;
            health = SensorHealth.Healthy;
        }
        else if (_lastValidCpuTempAt.HasValue &&
                 (raw.Timestamp - _lastValidCpuTempAt.Value).TotalSeconds < staleTimeoutSeconds)
        {
            health = SensorHealth.Degraded;
            note ??= "CPU sıcaklık okuması geçici olarak kesildi.";
        }
        else
        {
            health = SensorHealth.Unavailable;
            note ??= raw.IsPawnIoInstalled || raw.IsHwInfoActive
                ? "CPU sıcaklık sensörü okunamıyor (Yönetici yetkisini kontrol edin)."
                : "CPU sıcaklık sensörü için HWiNFO64 Shared Memory veya PawnIO sürücüsü gerekli.";
        }

        // Detect HP Victus 16 45W STAPM fail-safe cap (sustained high load clamped near 42-46.5W).
        if (cpuLoad >= 75.0 && cpuPower is >= 41.5 and <= 46.8)
        {
            _consecutive45WCapSamples++;
        }
        else
        {
            _consecutive45WCapSamples = 0;
        }

        var isCapped45W = _consecutive45WCapSamples >= 3;

        return new TelemetrySnapshot(
            Timestamp: raw.Timestamp,
            CpuTempC: cpuTemp,
            CpuPackagePowerW: cpuPower,
            CpuClockMhz: cpuClock,
            CpuLoadPercent: cpuLoad,
            GpuTempC: gpuTemp,
            GpuPowerW: gpuPower,
            GpuLoadPercent: gpuLoad,
            GpuState: gpuState,
            IsOnAcPower: raw.IsOnAcPower,
            BatteryPercent: raw.BatteryPercent,
            IdleSeconds: Math.Max(0, raw.IdleSeconds),
            IsCpuPowerCapped45W: isCapped45W,
            ActiveSource: raw.SourceName,
            SensorHealth: health,
            IsPawnIoInstalled: raw.IsPawnIoInstalled,
            IsHwInfoActive: raw.IsHwInfoActive,
            IsInResumeGracePeriod: raw.IsInResumeGracePeriod,
            DiagnosticNote: note,
            CpuFanRpm: raw.CpuFanRpm is >= 0 and <= 8000 ? raw.CpuFanRpm : null,
            GpuFanRpm: raw.GpuFanRpm is >= 0 and <= 8000 ? raw.GpuFanRpm : null,
            BatteryDischargeW: batteryDischargeW
        );
    }

    private static double? ValidateRange(double? value, double min, double max)
    {
        if (!value.HasValue || double.IsNaN(value.Value) || double.IsInfinity(value.Value))
        {
            return null;
        }

        return value.Value >= min && value.Value <= max ? value.Value : null;
    }
}
