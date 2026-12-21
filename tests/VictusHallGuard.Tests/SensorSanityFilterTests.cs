using VictusHallGuard.Models;
using VictusHallGuard.Services.Telemetry;

namespace VictusHallGuard.Tests;

public sealed class SensorSanityFilterTests
{
    [Fact]
    public void Filters_Rtx4060_D3Cold_588W_Glitch()
    {
        var filter = new SensorSanityFilter();
        var raw = new RawTelemetryReading(
            Timestamp: DateTimeOffset.UtcNow,
            CpuTempC: 55.0,
            CpuPackagePowerW: 18.5,
            CpuClockMhz: 3800,
            CpuLoadPercent: 25,
            GpuTempC: 43.0,
            GpuPowerW: 588.21, // Exact glitch observed live on Victus 16 (8BD4)
            GpuLoadPercent: 0,
            IsOnAcPower: false,
            BatteryPercent: 10,
            IdleSeconds: 0,
            SourceName: "PawnIO + NVML",
            IsPawnIoInstalled: true,
            IsHwInfoActive: false,
            IsInResumeGracePeriod: false);

        var snap = filter.Process(raw, staleTimeoutSeconds: 10);

        Assert.Equal(SensorHealth.Healthy, snap.SensorHealth);
        Assert.Equal(GpuState.D3ColdOrSleeping, snap.GpuState);
        Assert.Null(snap.GpuPowerW);
        Assert.Null(snap.GpuTempC);
        Assert.Contains("D3Cold", snap.DiagnosticNote);
    }

    [Fact]
    public void Rejects_Impossible_Cpu_Readings_And_Marks_Unavailable()
    {
        var filter = new SensorSanityFilter();
        var raw = new RawTelemetryReading(
            Timestamp: DateTimeOffset.UtcNow,
            CpuTempC: 0.0,
            CpuPackagePowerW: double.NaN,
            CpuClockMhz: 99999,
            CpuLoadPercent: 150,
            GpuTempC: null,
            GpuPowerW: null,
            GpuLoadPercent: null,
            IsOnAcPower: true,
            BatteryPercent: 100,
            IdleSeconds: 0,
            SourceName: "Fallback",
            IsPawnIoInstalled: false,
            IsHwInfoActive: false,
            IsInResumeGracePeriod: false);

        var snap = filter.Process(raw, staleTimeoutSeconds: 10);

        Assert.Null(snap.CpuTempC);
        Assert.Null(snap.CpuPackagePowerW);
        Assert.Null(snap.CpuClockMhz);
        Assert.Null(snap.CpuLoadPercent);
        Assert.Equal(SensorHealth.Unavailable, snap.SensorHealth);
    }

    [Fact]
    public void Detects_45W_Stapm_Cap_After_Three_Sustained_HighLoad_Samples()
    {
        var filter = new SensorSanityFilter();
        var t0 = DateTimeOffset.UtcNow;

        TelemetrySnapshot? last = null;
        for (int i = 0; i < 3; i++)
        {
            var raw = new RawTelemetryReading(
                t0.AddSeconds(i * 2), 80.0, 44.8, 4100, 92.0,
                65.0, 80.0, 70.0, true, 100, 0,
                "HWiNFO64", false, true, false);
            last = filter.Process(raw, staleTimeoutSeconds: 10);
        }

        Assert.NotNull(last);
        Assert.True(last!.IsCpuPowerCapped45W);
    }
}
