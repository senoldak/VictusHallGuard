using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using VictusHallGuard.Models;

namespace VictusHallGuard.Services.Telemetry;

/// <summary>
/// Orchestrates multi-layer telemetry with priority:
/// 1) HWiNFO64 Shared Memory (zero-driver, anti-cheat safe)
/// 2) LibreHardwareMonitorLib 0.9.6 + PawnIO (signed modern driver)
/// 3) NVML (nvml.dll) + Windows PerformanceCounter / ACPI fallback
/// Applies SensorSanityFilter and post-resume ACPI grace period.
/// </summary>
public sealed class CompositeTelemetryService : IDisposable
{
    private readonly HwInfoSharedMemoryProvider _hwInfo = new();
    private readonly PawnIoLhmProvider _pawnIo = new();
    private readonly NvmlGpuProvider _nvml = new();
    private readonly HpWmiFanReader _hpFanReader = new();
    private readonly SensorSanityFilter _sanityFilter = new();
    private readonly PerformanceCounter? _cpuLoadCounter;

    private DateTimeOffset _resumeGraceUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _lastBatteryDischargePoll = DateTimeOffset.MinValue;
    private double? _cachedBatteryDischargeW;

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo plii);

    public CompositeTelemetryService()
    {
        try
        {
            _cpuLoadCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total", readOnly: true);
            _cpuLoadCounter.NextValue(); // Prime first sample
        }
        catch
        {
            _cpuLoadCounter = null;
        }
    }

    public void NotifySystemResumed(int gracePeriodSeconds)
    {
        _resumeGraceUntil = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(gracePeriodSeconds, 5, 60));
    }

    public TelemetrySnapshot Sample(AppConfig config, bool includeReadOnlyFans = false)
    {
        var now = DateTimeOffset.UtcNow;
        bool inGrace = now < _resumeGraceUntil;

        var hwInfo = _hwInfo.Read();
        var pawn = hwInfo.IsActive && hwInfo.CpuTempC.HasValue
            ? new LhmReading(false, _pawnIo.IsPawnIoInstalled, null, null, null, null)
            : _pawnIo.Read();

        var nvml = _nvml.Read();

        double? cpuTemp = hwInfo.CpuTempC ?? pawn.CpuTempC;
        double? cpuPower = hwInfo.CpuPackagePowerW ?? pawn.CpuPackagePowerW;
        double? cpuClock = hwInfo.CpuClockMhz ?? pawn.CpuClockMhz;
        double? cpuLoad = hwInfo.CpuLoadPercent ?? pawn.CpuLoadPercent ?? ReadWindowsCpuLoad();

        string source;
        if (hwInfo.IsActive && hwInfo.CpuTempC.HasValue)
        {
            source = "HWiNFO64 Shared Memory + NVML";
        }
        else if (pawn.IsAvailable && pawn.CpuTempC.HasValue)
        {
            source = "PawnIO (LHM 0.9.6) + NVML";
        }
        else
        {
            // Driverless ACPI fallback (skipped during post-resume ACPI grace period).
            if (!inGrace)
            {
                cpuTemp ??= ReadAcpiThermalZoneC();
            }
            source = cpuTemp.HasValue ? "Windows ACPI + NVML" : "NVML + Windows Fallback";
        }

        double? gpuTemp = nvml.TempC ?? hwInfo.GpuTempC;
        double? gpuPower = nvml.PowerW ?? hwInfo.GpuPowerW;
        double? gpuLoad = nvml.LoadPercent ?? hwInfo.GpuLoadPercent;

        var (isOnAc, batteryPct) = ReadPowerStatus();
        double? batteryDischargeW = ReadBatteryDischargeWattsThrottled(isOnAc, now);
        double idleSeconds = ReadIdleSeconds();
        var fans = _hpFanReader.ReadThrottled(now, allowQuery: includeReadOnlyFans && !inGrace);

        var raw = new RawTelemetryReading(
            Timestamp: now,
            CpuTempC: cpuTemp,
            CpuPackagePowerW: cpuPower,
            CpuClockMhz: cpuClock,
            CpuLoadPercent: cpuLoad,
            GpuTempC: gpuTemp,
            GpuPowerW: gpuPower,
            GpuLoadPercent: gpuLoad,
            IsOnAcPower: isOnAc,
            BatteryPercent: batteryPct,
            IdleSeconds: idleSeconds,
            SourceName: source,
            IsPawnIoInstalled: pawn.IsPawnIoInstalled,
            IsHwInfoActive: hwInfo.IsActive,
            IsInResumeGracePeriod: inGrace,
            CpuFanRpm: fans.CpuFanRpm,
            GpuFanRpm: fans.GpuFanRpm,
            BatteryDischargeW: batteryDischargeW
        );

        return _sanityFilter.Process(raw, config.SensorStaleTimeoutSeconds);
    }

    private double? ReadWindowsCpuLoad()
    {
        try
        {
            return _cpuLoadCounter?.NextValue();
        }
        catch
        {
            return null;
        }
    }

    private static double? ReadAcpiThermalZoneC()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            double? maxTemp = null;
            foreach (ManagementObject obj in searcher.Get())
            {
                if (obj["CurrentTemperature"] is uint rawKelvinTenths && rawKelvinTenths > 2732)
                {
                    double c = (rawKelvinTenths / 10.0) - 273.15;
                    if (maxTemp is null || c > maxTemp.Value)
                    {
                        maxTemp = c;
                    }
                }
            }
            return maxTemp;
        }
        catch
        {
            return null;
        }
    }

    private double? ReadBatteryDischargeWattsThrottled(bool isOnAc, DateTimeOffset now)
    {
        if (isOnAc)
        {
            _cachedBatteryDischargeW = null;
            return null;
        }

        if ((now - _lastBatteryDischargePoll).TotalSeconds < 4.0)
        {
            return _cachedBatteryDischargeW;
        }

        _lastBatteryDischargePoll = now;
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT DischargeRate, PowerOnline FROM BatteryStatus");
            foreach (ManagementObject obj in searcher.Get())
            {
                using (obj)
                {
                    if (obj["PowerOnline"] is bool online && online)
                    {
                        _cachedBatteryDischargeW = null;
                        return null;
                    }

                    if (obj["DischargeRate"] is uint mw && mw > 0 && mw <= 150_000)
                    {
                        _cachedBatteryDischargeW = mw / 1000.0;
                        return _cachedBatteryDischargeW;
                    }
                }
            }
        }
        catch
        {
            // Battery WMI unavailable; keep null safely.
        }

        _cachedBatteryDischargeW = null;
        return null;
    }

    private static (bool IsOnAc, int? BatteryPercent) ReadPowerStatus()
    {
        try
        {
            var status = SystemInformation.PowerStatus;
            bool isOnAc = status.PowerLineStatus == PowerLineStatus.Online;
            int? pct = status.BatteryLifePercent is >= 0f and <= 1f
                ? (int)Math.Round(status.BatteryLifePercent * 100.0)
                : null;
            return (isOnAc, pct);
        }
        catch
        {
            return (true, null);
        }
    }

    private static double ReadIdleSeconds()
    {
        try
        {
            var info = new LastInputInfo { cbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
            if (!GetLastInputInfo(ref info))
            {
                return 0;
            }

            uint tickCount = unchecked((uint)Environment.TickCount);
            uint elapsedMs = unchecked(tickCount - info.dwTime);
            return elapsedMs / 1000.0;
        }
        catch
        {
            return 0;
        }
    }

    public void Dispose()
    {
        _pawnIo.Dispose();
        _nvml.Dispose();
        _cpuLoadCounter?.Dispose();
    }
}
