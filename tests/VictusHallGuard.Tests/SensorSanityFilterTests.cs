using VictusHallGuard.Models;
using VictusHallGuard.Services.Guard;
using VictusHallGuard.Services.Telemetry;

namespace VictusHallGuard.Tests;

public sealed class SensorSanityFilterTests
{
    [Fact]
    public void Filters_Rtx4060_588W_Power_Glitch_While_Preserving_Valid_Temp()
    {
        var filter = new SensorSanityFilter();
        var raw = new RawTelemetryReading(
            Timestamp: DateTimeOffset.UtcNow,
            CpuTempC: 55.0,
            CpuPackagePowerW: 18.5,
            CpuClockMhz: 3800,
            CpuLoadPercent: 25,
            GpuTempC: 75.0,
            GpuPowerW: 588.21, // Exact glitch observed live on Victus 16 (8BD4) while stuck in D0/P3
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
        Assert.Equal(GpuState.Active, snap.GpuState);
        Assert.Null(snap.GpuPowerW);
        Assert.Equal(75.0, snap.GpuTempC);
        Assert.Equal(0.0, snap.GpuLoadPercent);
        Assert.Contains("588", snap.DiagnosticNote);
    }

    [Fact]
    public void Marks_D3Cold_When_Power_Glitched_And_Temp_Missing()
    {
        var filter = new SensorSanityFilter();
        var raw = new RawTelemetryReading(
            Timestamp: DateTimeOffset.UtcNow,
            CpuTempC: 55.0,
            CpuPackagePowerW: 18.5,
            CpuClockMhz: 3800,
            CpuLoadPercent: 25,
            GpuTempC: null,
            GpuPowerW: 588.21,
            GpuLoadPercent: null,
            IsOnAcPower: false,
            BatteryPercent: 50,
            IdleSeconds: 0,
            SourceName: "PawnIO + NVML",
            IsPawnIoInstalled: true,
            IsHwInfoActive: false,
            IsInResumeGracePeriod: false);

        var snap = filter.Process(raw, staleTimeoutSeconds: 10);

        Assert.Equal(GpuState.D3ColdOrSleeping, snap.GpuState);
        Assert.Null(snap.GpuPowerW);
        Assert.Null(snap.GpuTempC);
        Assert.Contains("588", snap.DiagnosticNote);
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

    [Fact]
    public void Validates_BatteryDischargeW_Range()
    {
        var filter = new SensorSanityFilter();
        var valid = filter.Process(new RawTelemetryReading(
            DateTimeOffset.UtcNow, 55.0, 12.0, 3200, 15.0,
            null, null, null, false, 70, 0,
            "Test", true, false, false, BatteryDischargeW: 36.4), 10);
        Assert.Equal(36.4, valid.BatteryDischargeW);

        var invalid = filter.Process(new RawTelemetryReading(
            DateTimeOffset.UtcNow, 55.0, 12.0, 3200, 15.0,
            null, null, null, false, 70, 0,
            "Test", true, false, false, BatteryDischargeW: 500.0), 10);
        Assert.Null(invalid.BatteryDischargeW);
    }

    private static readonly DateTimeOffset T = new(2026, 12, 24, 0, 1, 0, TimeSpan.Zero);

    private static RawTelemetryReading GpuSample(double seconds, double? gpuTemp, double? gpuLoad, double cpuTemp = 40) => new(
        Timestamp: T.AddSeconds(seconds),
        CpuTempC: cpuTemp,
        CpuPackagePowerW: 9,
        CpuClockMhz: 3800,
        CpuLoadPercent: 5,
        GpuTempC: gpuTemp,
        GpuPowerW: 18,
        GpuLoadPercent: gpuLoad,
        IsOnAcPower: true,
        BatteryPercent: 90,
        IdleSeconds: 0,
        SourceName: "PawnIO + NVML",
        IsPawnIoInstalled: true,
        IsHwInfoActive: false,
        IsInResumeGracePeriod: false);

    [Fact]
    public void Max_Fan_Is_Released_When_Idle_Gpu_Temperature_Is_Frozen_Above_Recovery()
    {
        // Seen live: CPU spike engaged Max Fan, then NVML stayed at 59°C (> 58°C) for half an hour.
        var filter = new SensorSanityFilter();
        var engine = new ThermalGuardEngine();
        var cfg = new AppConfig { EnableAutoMaxFan = true, EnableSmartFan = false };
        bool Step(double s, double gpu, double cpu) =>
            engine.Evaluate(filter.Process(GpuSample(s, gpu, 0, cpu), 10), cfg).ShouldEnableMaxFan;

        for (int s = 0; s < 8; s += 2) Step(s, 59, 82);
        Assert.True(Step(8, 59, 82));

        bool on = true;
        for (int s = 10; s <= 100; s += 2) on = Step(s, s % 22 == 0 ? 34 : 59, 40);
        Assert.False(on);
        for (int s = 102; s <= 600; s += 2) Assert.False(Step(s, 59, 40));
    }

    [Fact]
    public void Smart_Fan_Is_Released_When_Idle_Gpu_Temperature_Is_Frozen()
    {
        var filter = new SensorSanityFilter();
        var engine = new ThermalGuardEngine();
        var cfg = new AppConfig();
        int Step(double s, double cpu) =>
            engine.Evaluate(filter.Process(GpuSample(s, 70, 0, cpu), 10), cfg).SmartFanLevel;

        for (int s = 0; s < 40; s += 2) Step(s, 80);
        Assert.True(Step(40, 80) > 0);

        int level = 0;
        for (int s = 42; s <= 600; s += 2) level = Step(s, 40);
        Assert.Equal(0, level);
    }

    [Fact]
    public void Steady_Hot_Gpu_Under_Load_Is_Never_Treated_As_Frozen()
    {
        var filter = new SensorSanityFilter();
        for (int s = 0; s <= 600; s += 2)
        {
            Assert.Equal(83.0, filter.Process(GpuSample(s, 83, 98), 10).GpuTempC);
        }
    }

    [Fact]
    public void Frozen_Gpu_Temperature_Is_Trusted_Again_On_Load_Or_Change()
    {
        var filter = new SensorSanityFilter();
        for (int s = 0; s < 60; s += 2) Assert.Equal(72.0, filter.Process(GpuSample(s, 72, 0), 10).GpuTempC);

        var frozen = filter.Process(GpuSample(60, 72, 0), 10);
        Assert.Null(frozen.GpuTempC);
        Assert.Contains("72", frozen.DiagnosticNote);

        Assert.Equal(75.0, filter.Process(GpuSample(62, 75, 0), 10).GpuTempC);
        Assert.Null(filter.Process(GpuSample(64, 72, 0), 10).GpuTempC);
        Assert.Equal(72.0, filter.Process(GpuSample(66, 72, 60), 10).GpuTempC);
        Assert.Equal(72.0, filter.Process(GpuSample(68, 72, 0), 10).GpuTempC);
    }
}
