namespace VictusHallGuard.Models;

/// <summary>
/// Tracks per-session thermal peaks and throttling counters to help spot thermal paste
/// degradation or prolonged 45W STAPM clamping after gaming/workstation sessions.
/// </summary>
public sealed class SessionStats
{
    public DateTimeOffset StartedAt { get; private set; } = DateTimeOffset.Now;
    public double? MinCpuTempC { get; private set; }
    public double? MaxCpuTempC { get; private set; }
    public double? MaxCpuPowerW { get; private set; }
    public double? MaxGpuTempC { get; private set; }
    public double? MaxBatteryDischargeW { get; private set; }
    public int CriticalHitCount { get; private set; }
    public double Capped45WSeconds { get; private set; }

    private GuardState _previousState = GuardState.Normal;

    public void Record(TelemetrySnapshot s, GuardDecision d, double elapsedSeconds)
    {
        if (s.CpuTempC.HasValue)
        {
            MinCpuTempC = MinCpuTempC.HasValue ? Math.Min(MinCpuTempC.Value, s.CpuTempC.Value) : s.CpuTempC.Value;
            MaxCpuTempC = MaxCpuTempC.HasValue ? Math.Max(MaxCpuTempC.Value, s.CpuTempC.Value) : s.CpuTempC.Value;
        }

        if (s.CpuPackagePowerW.HasValue)
        {
            MaxCpuPowerW = MaxCpuPowerW.HasValue ? Math.Max(MaxCpuPowerW.Value, s.CpuPackagePowerW.Value) : s.CpuPackagePowerW.Value;
        }

        if (s.GpuTempC.HasValue)
        {
            MaxGpuTempC = MaxGpuTempC.HasValue ? Math.Max(MaxGpuTempC.Value, s.GpuTempC.Value) : s.GpuTempC.Value;
        }

        if (s.BatteryDischargeW.HasValue)
        {
            MaxBatteryDischargeW = MaxBatteryDischargeW.HasValue ? Math.Max(MaxBatteryDischargeW.Value, s.BatteryDischargeW.Value) : s.BatteryDischargeW.Value;
        }

        if (d.State == GuardState.Critical && _previousState != GuardState.Critical)
        {
            CriticalHitCount++;
        }

        if (s.IsCpuPowerCapped45W && elapsedSeconds > 0)
        {
            Capped45WSeconds += elapsedSeconds;
        }

        _previousState = d.State;
    }

    public void Reset()
    {
        StartedAt = DateTimeOffset.Now;
        MinCpuTempC = null;
        MaxCpuTempC = null;
        MaxCpuPowerW = null;
        MaxGpuTempC = null;
        MaxBatteryDischargeW = null;
        CriticalHitCount = 0;
        Capped45WSeconds = 0;
        _previousState = GuardState.Normal;
    }
}
