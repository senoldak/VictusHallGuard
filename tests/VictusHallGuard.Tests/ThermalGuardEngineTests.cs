using VictusHallGuard.Models;
using VictusHallGuard.Services.Guard;

namespace VictusHallGuard.Tests;

public sealed class ThermalGuardEngineTests
{
    private static TelemetrySnapshot MakeSnap(
        DateTimeOffset ts,
        double? cpuTemp,
        bool isOnAc = true,
        double idleSeconds = 0,
        SensorHealth health = SensorHealth.Healthy) =>
        new(
            Timestamp: ts,
            CpuTempC: cpuTemp,
            CpuPackagePowerW: 35.0,
            CpuClockMhz: 4000,
            CpuLoadPercent: 50,
            GpuTempC: 55,
            GpuPowerW: 40,
            GpuLoadPercent: 40,
            GpuState: GpuState.Active,
            IsOnAcPower: isOnAc,
            BatteryPercent: 80,
            IdleSeconds: idleSeconds,
            IsCpuPowerCapped45W: false,
            ActiveSource: "Test",
            SensorHealth: health,
            IsPawnIoInstalled: true,
            IsHwInfoActive: false,
            IsInResumeGracePeriod: false,
            DiagnosticNote: null);

    [Fact]
    public void Never_Reports_Normal_When_Cpu_Sensor_Unavailable()
    {
        var engine = new ThermalGuardEngine();
        var cfg = new AppConfig();
        var d = engine.Evaluate(MakeSnap(DateTimeOffset.UtcNow, null, health: SensorHealth.Unavailable), cfg);

        Assert.Equal(GuardState.SensorDegraded, d.State);
        Assert.False(d.ShouldCapCpuBoost);
        Assert.False(d.ShouldHibernateNow);
    }

    [Fact]
    public void Transitions_Through_Warning_Critical_And_Emergency_With_Debounce()
    {
        var engine = new ThermalGuardEngine();
        var cfg = new AppConfig
        {
            WarningTempC = 82,
            WarningTriggerSeconds = 5,
            CriticalTempC = 90,
            CriticalTriggerSeconds = 5,
            EmergencyTempC = 95,
            EmergencyTriggerSeconds = 10,
            EmergencyCountdownSeconds = 30
        };

        var t = new DateTimeOffset(2026, 12, 21, 20, 0, 0, TimeSpan.Zero);

        // Brief spike (2s) must NOT trigger Warning
        Assert.Equal(GuardState.Normal, engine.Evaluate(MakeSnap(t, 85), cfg).State);
        Assert.Equal(GuardState.Normal, engine.Evaluate(MakeSnap(t.AddSeconds(2), 85), cfg).State);

        // Sustained >=5s triggers Warning
        Assert.Equal(GuardState.Warning, engine.Evaluate(MakeSnap(t.AddSeconds(5), 85), cfg).State);

        // Sustained >=90C for 5s triggers Critical + Boost Cap
        engine.Evaluate(MakeSnap(t.AddSeconds(6), 91), cfg);
        var crit = engine.Evaluate(MakeSnap(t.AddSeconds(11), 91), cfg);
        Assert.Equal(GuardState.Critical, crit.State);
        Assert.True(crit.ShouldCapCpuBoost);

        // Sustained >=95C for 10s triggers EmergencyCountdown
        engine.Evaluate(MakeSnap(t.AddSeconds(12), 96), cfg);
        var countdown = engine.Evaluate(MakeSnap(t.AddSeconds(22), 96), cfg);
        Assert.Equal(GuardState.EmergencyCountdown, countdown.State);
        Assert.True(countdown.ShouldShowEmergencyCountdown);
        Assert.False(countdown.ShouldHibernateNow);

        // After 30s countdown completes -> Hibernate now
        var hibernate = engine.Evaluate(MakeSnap(t.AddSeconds(52), 96), cfg);
        Assert.Equal(GuardState.EmergencyTriggered, hibernate.State);
        Assert.True(hibernate.ShouldHibernateNow);
    }

    [Fact]
    public void Idle_Unattended_Lid_Guard_Triggers_And_Cancels_On_User_Return()
    {
        var engine = new ThermalGuardEngine();
        var cfg = new AppConfig { IdleHibernateBatteryMinutes = 10, EmergencyCountdownSeconds = 30 };
        var t = new DateTimeOffset(2026, 12, 21, 20, 0, 0, TimeSpan.Zero);

        // On battery, 10 min (600s) idle -> starts countdown
        var d1 = engine.Evaluate(MakeSnap(t, 50, isOnAc: false, idleSeconds: 605), cfg);
        Assert.Equal(GuardState.EmergencyCountdown, d1.State);
        Assert.Equal(EmergencyReason.IdleUnattendedLidGuard, d1.EmergencyReason);
        Assert.True(d1.ShouldShowEmergencyCountdown);

        // User moves mouse (idleSeconds = 1) -> auto-cancels
        var d2 = engine.Evaluate(MakeSnap(t.AddSeconds(5), 50, isOnAc: false, idleSeconds: 1), cfg);
        Assert.Equal(GuardState.Normal, d2.State);
        Assert.False(d2.ShouldShowEmergencyCountdown);
    }

    [Fact]
    public void StayAwakeBypass_Suppresses_Idle_Hibernate()
    {
        var engine = new ThermalGuardEngine();
        var cfg = new AppConfig { IdleHibernateAcMinutes = 5, StayAwakeBypass = true };
        var d = engine.Evaluate(MakeSnap(DateTimeOffset.UtcNow, 55, isOnAc: true, idleSeconds: 3600), cfg);

        Assert.Equal(GuardState.Normal, d.State);
        Assert.False(d.ShouldShowEmergencyCountdown);
    }

    [Fact]
    public void LowBattery_Triggers_Countdown_On_Battery_And_Cancels_When_Plugged_In()
    {
        var engine = new ThermalGuardEngine();
        var cfg = new AppConfig { LowBatteryHibernatePercent = 8, EmergencyCountdownSeconds = 30 };
        var t = new DateTimeOffset(2026, 12, 21, 20, 0, 0, TimeSpan.Zero);

        var lowBatSnap = MakeSnap(t, 48, isOnAc: false) with { BatteryPercent = 7 };
        var d1 = engine.Evaluate(lowBatSnap, cfg);
        Assert.Equal(GuardState.EmergencyCountdown, d1.State);
        Assert.Equal(EmergencyReason.LowBatteryGuard, d1.EmergencyReason);
        Assert.True(d1.ShouldShowEmergencyCountdown);

        // Plugged into charger -> auto-cancels
        var acSnap = MakeSnap(t.AddSeconds(5), 48, isOnAc: true) with { BatteryPercent = 7 };
        var d2 = engine.Evaluate(acSnap, cfg);
        Assert.Equal(GuardState.Normal, d2.State);
        Assert.False(d2.ShouldShowEmergencyCountdown);
    }

    [Fact]
    public void BatteryCoolMode_Caps_Boost_Only_On_Battery()
    {
        var engine = new ThermalGuardEngine();
        var cfg = new AppConfig { CapBoostOnBattery = true };
        var t = DateTimeOffset.UtcNow;

        Assert.True(engine.Evaluate(MakeSnap(t, 50, isOnAc: false), cfg).ShouldCapCpuBoost);
        Assert.False(engine.Evaluate(MakeSnap(t.AddSeconds(2), 50, isOnAc: true), cfg).ShouldCapCpuBoost);
    }

    [Fact]
    public void SessionStats_Tracks_Peaks_And_Resets_Cleanly()
    {
        var stats = new SessionStats();
        var t = DateTimeOffset.UtcNow;
        var normalDec = new GuardDecision(GuardState.Normal, EmergencyReason.None, false, false, false, "Normal", false);
        var critDec = new GuardDecision(GuardState.Critical, EmergencyReason.None, true, false, false, "Critical", false);

        stats.Record(MakeSnap(t, 52.0) with { CpuPackagePowerW = 20.0, GpuTempC = 45.0, BatteryDischargeW = 15.0 }, normalDec, 2);
        stats.Record(MakeSnap(t.AddSeconds(2), 91.5) with { CpuPackagePowerW = 44.9, GpuTempC = 71.0, BatteryDischargeW = 36.2 }, critDec, 2);

        Assert.Equal(52.0, stats.MinCpuTempC);
        Assert.Equal(91.5, stats.MaxCpuTempC);
        Assert.Equal(44.9, stats.MaxCpuPowerW);
        Assert.Equal(71.0, stats.MaxGpuTempC);
        Assert.Equal(36.2, stats.MaxBatteryDischargeW);
        Assert.Equal(1, stats.CriticalHitCount);

        stats.Reset();
        Assert.Null(stats.MaxCpuTempC);
        Assert.Null(stats.MaxBatteryDischargeW);
        Assert.Equal(0, stats.CriticalHitCount);
    }

    [Fact]
    public void Warns_When_Dgpu_Is_Hot_And_Idle_Sustained_Without_Boost_Cap_Or_Hibernate()
    {
        var engine = new ThermalGuardEngine();
        var cfg = new AppConfig();
        var t = new DateTimeOffset(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);

        var idleHot = MakeSnap(t, 55.0) with { GpuTempC = 75.0, GpuLoadPercent = 0.0, GpuState = GpuState.Active };

        // Before 20s debounce -> stays Normal
        Assert.Equal(GuardState.Normal, engine.Evaluate(idleHot, cfg).State);
        Assert.Equal(GuardState.Normal, engine.Evaluate(idleHot with { Timestamp = t.AddSeconds(10) }, cfg).State);

        // At 20s -> Warning diagnostic message, NO boost cap, NO hibernate
        var warn = engine.Evaluate(idleHot with { Timestamp = t.AddSeconds(20) }, cfg);
        Assert.Equal(GuardState.Warning, warn.State);
        Assert.Contains("dGPU", warn.StatusMessage);
        Assert.False(warn.ShouldCapCpuBoost);
        Assert.False(warn.ShouldShowEmergencyCountdown);
        Assert.False(warn.ShouldHibernateNow);

        // Under actual GPU load (80%) -> warning clears immediately
        var loadedHot = idleHot with { Timestamp = t.AddSeconds(25), GpuLoadPercent = 80.0 };
        var normal = engine.Evaluate(loadedHot, cfg);
        Assert.Equal(GuardState.Normal, normal.State);
    }

    [Fact]
    public void Warns_On_Sustained_Battery_Power_Leak_When_Cpu_Is_Idle()
    {
        var engine = new ThermalGuardEngine();
        var cfg = new AppConfig { CapBoostOnBattery = false };
        var t = new DateTimeOffset(2026, 12, 22, 16, 30, 0, TimeSpan.Zero);

        var leak = MakeSnap(t, 52.0, isOnAc: false) with
        {
            CpuPackagePowerW = 7.0,
            BatteryDischargeW = 36.0,
            GpuTempC = null,
            GpuState = GpuState.D3ColdOrSleeping
        };

        Assert.Equal(GuardState.Normal, engine.Evaluate(leak, cfg).State);
        var warn = engine.Evaluate(leak with { Timestamp = t.AddSeconds(20) }, cfg);
        Assert.Equal(GuardState.Warning, warn.State);
        Assert.Contains("36 W", warn.StatusMessage);
        Assert.False(warn.ShouldCapCpuBoost);
        Assert.False(warn.ShouldHibernateNow);

        // Plugged into AC -> clears immediately
        var onAc = leak with { Timestamp = t.AddSeconds(25), IsOnAcPower = true };
        Assert.Equal(GuardState.Normal, engine.Evaluate(onAc, cfg).State);
    }

    [Fact]
    public void AutoMaxFan_Is_Disabled_By_Default()
    {
        var engine = new ThermalGuardEngine();
        var cfg = new AppConfig { EnableSmartFan = false };
        Assert.False(cfg.EnableAutoMaxFan);
        var t = new DateTimeOffset(2026, 12, 23, 1, 0, 0, TimeSpan.Zero);

        var hot = MakeSnap(t, 85.0) with { GpuTempC = 82.0, GpuState = GpuState.Active };
        Assert.False(engine.Evaluate(hot, cfg).ShouldEnableMaxFan);
        Assert.False(engine.Evaluate(hot with { Timestamp = t.AddSeconds(15) }, cfg).ShouldEnableMaxFan);
    }

    [Fact]
    public void AutoMaxFan_Triggers_On_Hot_Gpu_And_Recovers_With_Hysteresis()
    {
        var engine = new ThermalGuardEngine();
        var cfg = new AppConfig { EnableAutoMaxFan = true, EnableSmartFan = false };
        var t = new DateTimeOffset(2026, 12, 23, 1, 0, 0, TimeSpan.Zero);

        // Cool CPU (55C), hot active GPU (72C >= 70C trigger)
        var hotGpu = MakeSnap(t, 55.0) with { GpuTempC = 72.0, GpuState = GpuState.Active };
        Assert.False(engine.Evaluate(hotGpu, cfg).ShouldEnableMaxFan);
        Assert.True(engine.Evaluate(hotGpu with { Timestamp = t.AddSeconds(6) }, cfg).ShouldEnableMaxFan);

        // Hysteresis band (64C > 58C recovery) -> stays active
        var midGpu = hotGpu with { Timestamp = t.AddSeconds(40), GpuTempC = 64.0 };
        Assert.True(engine.Evaluate(midGpu, cfg).ShouldEnableMaxFan);

        // Cooled below 58C -> waits 20s recovery before handing back to BIOS Auto
        var coolGpu = hotGpu with { Timestamp = t.AddSeconds(50), GpuTempC = 56.0 };
        Assert.True(engine.Evaluate(coolGpu, cfg).ShouldEnableMaxFan);
        Assert.False(engine.Evaluate(coolGpu with { Timestamp = t.AddSeconds(70) }, cfg).ShouldEnableMaxFan);
    }

    [Fact]
    public void AutoMaxFan_Releases_When_Both_Sensors_Unavailable()
    {
        var engine = new ThermalGuardEngine();
        var cfg = new AppConfig { EnableAutoMaxFan = true, EnableSmartFan = false };
        var t = new DateTimeOffset(2026, 12, 23, 1, 0, 0, TimeSpan.Zero);

        var hotCpu = MakeSnap(t, 82.0);
        engine.Evaluate(hotCpu, cfg);
        Assert.True(engine.Evaluate(hotCpu with { Timestamp = t.AddSeconds(6) }, cfg).ShouldEnableMaxFan);

        var degraded = hotCpu with
        {
            Timestamp = t.AddSeconds(10),
            CpuTempC = null,
            GpuTempC = null,
            GpuState = GpuState.D3ColdOrSleeping,
            SensorHealth = SensorHealth.Unavailable
        };
        Assert.False(engine.Evaluate(degraded, cfg).ShouldEnableMaxFan);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AutoMaxFan_Stays_On_Through_Whole_Hibernate_Countdown(bool lowBattery)
    {
        var engine = new ThermalGuardEngine();
        var cfg = new AppConfig { EnableAutoMaxFan = true, EnableSmartFan = false };
        var t = new DateTimeOffset(2026, 12, 23, 1, 0, 0, TimeSpan.Zero);

        var hot = MakeSnap(t, 85.0);
        engine.Evaluate(hot, cfg);
        Assert.True(engine.Evaluate(hot with { Timestamp = t.AddSeconds(6) }, cfg).ShouldEnableMaxFan);

        var trigger = lowBattery
            ? hot with { IsOnAcPower = false, BatteryPercent = 5 }
            : hot with { IdleSeconds = 100_000 };
        for (int s = 8; s <= 8 + cfg.EmergencyCountdownSeconds; s += 2)
        {
            var decision = engine.Evaluate(trigger with { Timestamp = t.AddSeconds(s) }, cfg);
            Assert.True(decision.ShouldShowEmergencyCountdown || decision.ShouldHibernateNow);
            Assert.True(decision.ShouldEnableMaxFan);
        }
    }

    [Fact]
    public void SmartFan_Holds_A_Level_And_Uses_Full_Speed_Only_As_Backup()
    {
        var engine = new ThermalGuardEngine();
        var cfg = new AppConfig { EnableSmartFan = true, EnableAutoMaxFan = true };
        var t = new DateTimeOffset(2026, 12, 23, 1, 0, 0, TimeSpan.Zero);
        GuardDecision At(int s, double? temp, SensorHealth health = SensorHealth.Healthy) =>
            engine.Evaluate(MakeSnap(t.AddSeconds(s), temp, health: health), cfg);

        // 82C would trigger plain Automatic Max Fan; the smart fan keeps handling it.
        for (int s = 0; s <= 20; s += 2) Assert.False(At(s, 82).ShouldEnableMaxFan);
        Assert.InRange(At(22, 82).SmartFanLevel, SmartFanGovernor.MinLevel, SmartFanGovernor.MaxLevel);

        At(24, 88);
        Assert.True(At(30, 88).ShouldEnableMaxFan);
        At(32, 74);
        var handover = At(52, 74);
        Assert.False(handover.ShouldEnableMaxFan);
        Assert.Equal(SmartFanGovernor.MaxLevel, handover.SmartFanLevel);

        Assert.Equal(SmartFanGovernor.MaxLevel, At(54, null, SensorHealth.Degraded).SmartFanLevel);
        Assert.Equal(0, At(56, null, SensorHealth.Unavailable).SmartFanLevel);
    }

    [Fact]
    public void SmartFan_Is_On_By_Default_And_Released_When_Turned_Off()
    {
        var engine = new ThermalGuardEngine();
        var cfg = new AppConfig();
        var t = new DateTimeOffset(2026, 12, 23, 1, 0, 0, TimeSpan.Zero);

        // A settings file from before the smart fan has no entry for it and gets the default too.
        Assert.True(System.Text.Json.JsonSerializer.Deserialize<AppConfig>("{}")!.EnableSmartFan);
        Assert.True(engine.Evaluate(MakeSnap(t.AddSeconds(2), 80), cfg).SmartFanLevel > 0);
        cfg.EnableSmartFan = false;
        Assert.Equal(0, engine.Evaluate(MakeSnap(t.AddSeconds(4), 80), cfg).SmartFanLevel);
    }

    [Theory]
    [InlineData(GpuState.D3ColdOrSleeping)]
    [InlineData(GpuState.Active)]
    public void AutoMaxFan_Holds_Through_Brief_Cpu_Dropout(GpuState gpuState)
    {
        var engine = new ThermalGuardEngine();
        var cfg = new AppConfig { EnableAutoMaxFan = true, EnableSmartFan = false };
        var t = new DateTimeOffset(2026, 12, 23, 1, 0, 0, TimeSpan.Zero);

        double? gpuTemp = gpuState == GpuState.Active ? 45.0 : null;
        var hot = MakeSnap(t, 88.0) with { GpuState = gpuState, GpuTempC = gpuTemp };
        engine.Evaluate(hot, cfg);
        engine.Evaluate(hot with { Timestamp = t.AddSeconds(6) }, cfg);

        var dropout = hot with { CpuTempC = null, SensorHealth = SensorHealth.Degraded };
        Assert.True(engine.Evaluate(dropout with { Timestamp = t.AddSeconds(8) }, cfg).ShouldEnableMaxFan);
        Assert.True(engine.Evaluate(dropout with { Timestamp = t.AddSeconds(30) }, cfg).ShouldEnableMaxFan);
    }
}
