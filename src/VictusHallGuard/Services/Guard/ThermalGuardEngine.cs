using VictusHallGuard.Models;

namespace VictusHallGuard.Services.Guard;

/// <summary>
/// Pure, deterministic thermal & unattended-lid protection state machine.
/// Enforces hysteresis, debounce timers, snooze/cancel handling, and
/// SensorDegraded visibility (never shows false-green Healthy without CPU temp).
/// </summary>
public sealed class ThermalGuardEngine
{
    private GuardState _state = GuardState.Normal;
    private EmergencyReason _emergencyReason = EmergencyReason.None;

    public const double IdleHotGpuTempC = 70.0;
    public const double IdleHotGpuMaxLoadPercent = 5.0;
    public const int IdleHotGpuTriggerSeconds = 20;

    public const double BatteryLeakMinDischargeW = 25.0;
    public const double BatteryLeakMaxCpuPowerW = 12.0;
    public const int BatteryLeakTriggerSeconds = 20;

    private DateTimeOffset? _aboveWarningSince;
    private DateTimeOffset? _belowWarningRecoverySince;
    private DateTimeOffset? _aboveCriticalSince;
    private DateTimeOffset? _belowCriticalRecoverySince;
    private DateTimeOffset? _aboveEmergencySince;
    private DateTimeOffset? _idleHotGpuSince;
    private DateTimeOffset? _batteryLeakSince;
    /// <summary>With the smart fan on, full speed waits for these, since the governor handles the range below.</summary>
    public const double SmartFanMaxCpuTempC = 85.0;
    public const double SmartFanMaxGpuTempC = 80.0;
    public const double SmartFanMaxRecoveryTempC = 75.0;

    private readonly SmartFanGovernor _smartFan = new();
    private bool _maxFanActive;
    private DateTimeOffset? _maxFanHotSince;
    private DateTimeOffset? _maxFanCoolSince;
    private DateTimeOffset? _countdownStartedAt;
    private DateTimeOffset _emergencySnoozedUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _idleSnoozedUntil = DateTimeOffset.MinValue;

    public GuardState CurrentState => _state;
    public EmergencyReason CurrentEmergencyReason => _emergencyReason;

    public void SnoozeEmergency(DateTimeOffset now, TimeSpan duration)
    {
        _emergencySnoozedUntil = now + duration;
        _idleSnoozedUntil = now + duration;
        _countdownStartedAt = null;
        _aboveEmergencySince = null;
        if (_state is GuardState.EmergencyCountdown or GuardState.EmergencyTriggered)
        {
            _state = GuardState.Critical;
            _emergencyReason = EmergencyReason.None;
        }
    }

    public void ResetAfterHibernateOrResume()
    {
        _state = GuardState.Normal;
        _emergencyReason = EmergencyReason.None;
        _aboveWarningSince = null;
        _belowWarningRecoverySince = null;
        _aboveCriticalSince = null;
        _belowCriticalRecoverySince = null;
        _aboveEmergencySince = null;
        _idleHotGpuSince = null;
        _batteryLeakSince = null;
        _maxFanActive = false;
        _maxFanHotSince = null;
        _maxFanCoolSince = null;
        _smartFan.Reset();
        _countdownStartedAt = null;
    }

    private bool EvaluateAutoMaxFan(TelemetrySnapshot snapshot, AppConfig config, DateTimeOffset now)
    {
        if (!config.EnableAutoMaxFan && !config.EnableSmartFan)
        {
            _maxFanActive = false;
            _maxFanHotSince = null;
            _maxFanCoolSince = null;
            return false;
        }

        bool hasCpu = snapshot.CpuTempC.HasValue;
        bool hasActiveGpu = snapshot.GpuState == GpuState.Active && snapshot.GpuTempC.HasValue;
        // A brief CPU dropout is neither hot nor cool: keep the current fan state until it is stale.
        bool cpuDropout = !hasCpu && snapshot.SensorHealth == SensorHealth.Degraded;
        if (!hasCpu && !hasActiveGpu)
        {
            if (cpuDropout)
            {
                return _maxFanActive;
            }

            // Never hold fans locked when both sensors are unavailable.
            _maxFanActive = false;
            _maxFanHotSince = null;
            _maxFanCoolSince = null;
            return false;
        }

        double Limit(double configured, double smart) => config.EnableSmartFan ? Math.Max(configured, smart) : configured;

        bool isHot = (hasCpu && snapshot.CpuTempC!.Value >= Limit(config.AutoMaxFanCpuTriggerTempC, SmartFanMaxCpuTempC))
                  || (hasActiveGpu && snapshot.GpuTempC!.Value >= Limit(config.AutoMaxFanGpuTriggerTempC, SmartFanMaxGpuTempC));

        bool isCool = !cpuDropout
                   && (!hasCpu || snapshot.CpuTempC!.Value <= Limit(config.AutoMaxFanCpuRecoveryTempC, SmartFanMaxRecoveryTempC))
                   && (!hasActiveGpu || snapshot.GpuTempC!.Value <= Limit(config.AutoMaxFanGpuRecoveryTempC, SmartFanMaxRecoveryTempC));

        if (!_maxFanActive)
        {
            _maxFanCoolSince = null;
            if (isHot)
            {
                _maxFanHotSince ??= now;
                if ((now - _maxFanHotSince.Value).TotalSeconds >= config.AutoMaxFanTriggerSeconds)
                {
                    _maxFanActive = true;
                    _maxFanHotSince = null;
                }
            }
            else
            {
                _maxFanHotSince = null;
            }
        }
        else
        {
            _maxFanHotSince = null;
            if (isCool)
            {
                _maxFanCoolSince ??= now;
                if ((now - _maxFanCoolSince.Value).TotalSeconds >= config.AutoMaxFanRecoverySeconds)
                {
                    _maxFanActive = false;
                    _maxFanCoolSince = null;
                }
            }
            else
            {
                _maxFanCoolSince = null;
            }
        }

        return _maxFanActive;
    }

    private int EvaluateSmartFan(TelemetrySnapshot snapshot, AppConfig config, bool maxFan, DateTimeOffset now)
    {
        if (!config.EnableSmartFan)
        {
            _smartFan.Reset();
            return 0;
        }

        if (maxFan)
        {
            _smartFan.ResumeFromTop(now);
            return _smartFan.Level;
        }

        if (snapshot.CpuTempC is not { } temp)
        {
            // Hold through a brief dropout, but never steer the fans without a CPU temperature.
            if (snapshot.SensorHealth != SensorHealth.Degraded)
            {
                _smartFan.Reset();
            }

            return _smartFan.Level;
        }

        if (snapshot.GpuState == GpuState.Active && snapshot.GpuTempC is { } gpuTemp)
        {
            temp = Math.Max(temp, gpuTemp);
        }

        return _smartFan.Update(temp, snapshot.CpuPackagePowerW, now);
    }

    public GuardDecision Evaluate(TelemetrySnapshot snapshot, AppConfig config)
    {
        var now = snapshot.Timestamp;
        bool batteryCoolCap = config.CapBoostOnBattery && !snapshot.IsOnAcPower;
        bool shouldEnableMaxFan = EvaluateAutoMaxFan(snapshot, config, now);
        int smartFanLevel = EvaluateSmartFan(snapshot, config, shouldEnableMaxFan, now);

        // 0) Low-battery S4 protection (prevents sudden power loss if left unattended on battery)
        bool lowBatteryTriggered = !snapshot.IsOnAcPower
            && snapshot.BatteryPercent.HasValue
            && snapshot.BatteryPercent.Value <= config.LowBatteryHibernatePercent
            && now >= _emergencySnoozedUntil;

        // 1) Check unattended-lid idle guard (works even if CPU temp sensor is unavailable!)
        bool idleTriggered = false;
        if (config.EnableIdleLidGuard && !config.StayAwakeBypass && now >= _idleSnoozedUntil)
        {
            double idleThresholdSeconds = (snapshot.IsOnAcPower
                ? config.IdleHibernateAcMinutes
                : config.IdleHibernateBatteryMinutes) * 60.0;

            if (snapshot.IdleSeconds >= idleThresholdSeconds)
            {
                idleTriggered = true;
            }
        }

        // 2) Handle active emergency countdown
        if (_state == GuardState.EmergencyCountdown && _countdownStartedAt.HasValue)
        {
            bool thermalStillHot = snapshot.CpuTempC.HasValue && snapshot.CpuTempC.Value >= config.CriticalRecoveryTempC;
            if (_emergencyReason == EmergencyReason.LowBatteryGuard && snapshot.IsOnAcPower)
            {
                // Plugged into AC charger -> cancel low-battery countdown automatically.
                _countdownStartedAt = null;
                _emergencyReason = EmergencyReason.None;
                _state = snapshot.SensorHealth == SensorHealth.Unavailable ? GuardState.SensorDegraded : GuardState.Normal;
            }
            else if (_emergencyReason == EmergencyReason.IdleUnattendedLidGuard && snapshot.IdleSeconds < 10)
            {
                // User returned to keyboard/mouse -> cancel idle countdown automatically.
                _countdownStartedAt = null;
                _emergencyReason = EmergencyReason.None;
                _state = snapshot.SensorHealth == SensorHealth.Unavailable ? GuardState.SensorDegraded : GuardState.Normal;
            }
            else if (_emergencyReason == EmergencyReason.ThermalEmergency && !thermalStillHot && snapshot.CpuTempC.HasValue)
            {
                // CPU cooled down safely during countdown.
                _countdownStartedAt = null;
                _aboveEmergencySince = null;
                _emergencyReason = EmergencyReason.None;
                _state = GuardState.Warning;
            }
            else
            {
                double elapsed = (now - _countdownStartedAt.Value).TotalSeconds;
                if (elapsed >= config.EmergencyCountdownSeconds)
                {
                    _state = GuardState.EmergencyTriggered;
                    return new GuardDecision(
                        State: _state,
                        EmergencyReason: _emergencyReason,
                        ShouldCapCpuBoost: config.EnableBoostCapOnCritical || batteryCoolCap,
                        ShouldShowEmergencyCountdown: false,
                        ShouldHibernateNow: true,
                        StatusMessage: _emergencyReason switch
                        {
                            EmergencyReason.ThermalEmergency => "ACİL: Sıcaklık kritik seviyede — Hibernate (S4) başlatılıyor.",
                            EmergencyReason.LowBatteryGuard => $"DÜŞÜK PİL (%{snapshot.BatteryPercent}): Güvenli Hibernate (S4) başlatılıyor.",
                            _ => "UNUTULAN KAPAK KORUMASI: Boşta kalma süresi doldu — Hibernate (S4) başlatılıyor."
                        },
                        ShouldEnableMaxFan: shouldEnableMaxFan,
                        SmartFanLevel: smartFanLevel
                    );
                }

                int remaining = Math.Max(1, (int)Math.Ceiling(config.EmergencyCountdownSeconds - elapsed));
                return new GuardDecision(
                    State: _state,
                    EmergencyReason: _emergencyReason,
                    ShouldCapCpuBoost: config.EnableBoostCapOnCritical || batteryCoolCap,
                    ShouldShowEmergencyCountdown: true,
                    ShouldHibernateNow: false,
                    StatusMessage: _emergencyReason switch
                    {
                        EmergencyReason.ThermalEmergency => $"ACİL SICAKLIK ({snapshot.CpuTempC:F0}°C): {remaining} sn içinde Hibernate (S4).",
                        EmergencyReason.LowBatteryGuard => $"DÜŞÜK PİL (%{snapshot.BatteryPercent}): {remaining} sn içinde Hibernate (S4).",
                        _ => $"BOŞTA KALMA KORUMASI: {remaining} sn içinde Hibernate (S4)."
                    },
                    ShouldEnableMaxFan: shouldEnableMaxFan,
                    SmartFanLevel: smartFanLevel
                );
            }
        }

        // 3) Trigger low-battery or idle countdown if threshold exceeded
        if (lowBatteryTriggered && _state != GuardState.EmergencyTriggered)
        {
            _state = GuardState.EmergencyCountdown;
            _emergencyReason = EmergencyReason.LowBatteryGuard;
            _countdownStartedAt = now;
            return new GuardDecision(
                State: _state,
                EmergencyReason: _emergencyReason,
                ShouldCapCpuBoost: batteryCoolCap,
                ShouldShowEmergencyCountdown: true,
                ShouldHibernateNow: false,
                StatusMessage: $"Düşük pil (%{snapshot.BatteryPercent} ≤ %{config.LowBatteryHibernatePercent}) — {config.EmergencyCountdownSeconds} sn içinde Hibernate (S4).",
                ShouldEnableMaxFan: shouldEnableMaxFan,
                SmartFanLevel: smartFanLevel
            );
        }

        if (idleTriggered && _state != GuardState.EmergencyTriggered)
        {
            _state = GuardState.EmergencyCountdown;
            _emergencyReason = EmergencyReason.IdleUnattendedLidGuard;
            _countdownStartedAt = now;
            return new GuardDecision(
                State: _state,
                EmergencyReason: _emergencyReason,
                ShouldCapCpuBoost: batteryCoolCap,
                ShouldShowEmergencyCountdown: true,
                ShouldHibernateNow: false,
                StatusMessage: $"Boşta kalma eşiği aşıldı — {config.EmergencyCountdownSeconds} sn içinde Hibernate (S4).",
                ShouldEnableMaxFan: shouldEnableMaxFan,
                SmartFanLevel: smartFanLevel
            );
        }

        // 4) Never show false-green Healthy if CPU temperature is unavailable
        if (snapshot.SensorHealth == SensorHealth.Unavailable || !snapshot.CpuTempC.HasValue)
        {
            _state = GuardState.SensorDegraded;
            _aboveWarningSince = null;
            _aboveCriticalSince = null;
            _aboveEmergencySince = null;
            return new GuardDecision(
                State: GuardState.SensorDegraded,
                EmergencyReason: EmergencyReason.None,
                ShouldCapCpuBoost: batteryCoolCap,
                ShouldShowEmergencyCountdown: false,
                ShouldHibernateNow: false,
                StatusMessage: snapshot.DiagnosticNote ?? "CPU sıcaklık sensörü okunamıyor.",
                ShouldEnableMaxFan: shouldEnableMaxFan,
                SmartFanLevel: smartFanLevel
            );
        }

        double temp = snapshot.CpuTempC.Value;

        // 5) Emergency thermal check (>= EmergencyTempC for EmergencyTriggerSeconds)
        if (config.AutoHibernateOnEmergency && now >= _emergencySnoozedUntil && temp >= config.EmergencyTempC)
        {
            _aboveEmergencySince ??= now;
            if ((now - _aboveEmergencySince.Value).TotalSeconds >= config.EmergencyTriggerSeconds)
            {
                _state = GuardState.EmergencyCountdown;
                _emergencyReason = EmergencyReason.ThermalEmergency;
                _countdownStartedAt = now;
                return new GuardDecision(
                    State: _state,
                    EmergencyReason: _emergencyReason,
                    ShouldCapCpuBoost: config.EnableBoostCapOnCritical,
                    ShouldShowEmergencyCountdown: true,
                    ShouldHibernateNow: false,
                    StatusMessage: $"ACİL SICAKLIK ({temp:F1}°C ≥ {config.EmergencyTempC:F0}°C): {config.EmergencyCountdownSeconds} sn geri sayım başladı.",
                    ShouldEnableMaxFan: shouldEnableMaxFan,
                    SmartFanLevel: smartFanLevel
                );
            }
        }
        else
        {
            _aboveEmergencySince = null;
        }

        // 6) Critical / Warning / Normal transitions with hysteresis
        if (temp >= config.CriticalTempC)
        {
            _aboveCriticalSince ??= now;
            _belowCriticalRecoverySince = null;
            if (_state != GuardState.Critical &&
                (now - _aboveCriticalSince.Value).TotalSeconds >= config.CriticalTriggerSeconds)
            {
                _state = GuardState.Critical;
            }
        }
        else
        {
            _aboveCriticalSince = null;
            if (_state == GuardState.Critical && temp <= config.CriticalRecoveryTempC)
            {
                _belowCriticalRecoverySince ??= now;
                if ((now - _belowCriticalRecoverySince.Value).TotalSeconds >= config.CriticalRecoverySeconds)
                {
                    _state = GuardState.Warning;
                    _belowCriticalRecoverySince = null;
                }
            }
            else
            {
                _belowCriticalRecoverySince = null;
            }
        }

        if (_state != GuardState.Critical)
        {
            if (temp >= config.WarningTempC)
            {
                _aboveWarningSince ??= now;
                _belowWarningRecoverySince = null;
                if (_state is GuardState.Normal or GuardState.SensorDegraded &&
                    (now - _aboveWarningSince.Value).TotalSeconds >= config.WarningTriggerSeconds)
                {
                    _state = GuardState.Warning;
                }
            }
            else
            {
                _aboveWarningSince = null;
                if (_state == GuardState.Warning && temp <= config.WarningRecoveryTempC)
                {
                    _belowWarningRecoverySince ??= now;
                    if ((now - _belowWarningRecoverySince.Value).TotalSeconds >= config.WarningRecoverySeconds)
                    {
                        _state = GuardState.Normal;
                        _belowWarningRecoverySince = null;
                    }
                }
                else if (_state == GuardState.SensorDegraded)
                {
                    _state = GuardState.Normal;
                }
                else
                {
                    _belowWarningRecoverySince = null;
                }
            }
        }

        // 6.5) Diagnostic warning for an idle dGPU stuck hot in D0/P3 (never triggers boost cap or hibernate)
        bool idleHotGpuActive = false;
        if (snapshot.GpuState == GpuState.Active &&
            snapshot.GpuTempC is >= IdleHotGpuTempC &&
            (snapshot.GpuLoadPercent ?? 0.0) <= IdleHotGpuMaxLoadPercent)
        {
            _idleHotGpuSince ??= now;
            idleHotGpuActive = (now - _idleHotGpuSince.Value).TotalSeconds >= IdleHotGpuTriggerSeconds;
        }
        else
        {
            _idleHotGpuSince = null;
        }

        // 6.6) Diagnostic warning for hidden battery power leak (e.g. high discharge while CPU is idle)
        bool batteryLeakActive = false;
        if (!snapshot.IsOnAcPower &&
            snapshot.BatteryDischargeW is >= BatteryLeakMinDischargeW &&
            (snapshot.CpuPackagePowerW ?? 0.0) <= BatteryLeakMaxCpuPowerW)
        {
            _batteryLeakSince ??= now;
            batteryLeakActive = (now - _batteryLeakSince.Value).TotalSeconds >= BatteryLeakTriggerSeconds;
        }
        else
        {
            _batteryLeakSince = null;
        }

        bool capBoost = (_state == GuardState.Critical && config.EnableBoostCapOnCritical) || batteryCoolCap;
        var effectiveState = _state == GuardState.Normal && (idleHotGpuActive || batteryLeakActive)
            ? GuardState.Warning
            : _state;

        string message;
        if (_state == GuardState.Normal && idleHotGpuActive)
        {
            message = $"UYARI: dGPU boşta sıcak ({snapshot.GpuTempC:F0}°C, %{snapshot.GpuLoadPercent ?? 0:F0}) — D3Cold uykusuna geçmiyor.";
        }
        else if (_state == GuardState.Normal && batteryLeakActive)
        {
            message = $"UYARI: Yüksek pil tüketimi ({snapshot.BatteryDischargeW:F0} W), CPU sadece {snapshot.CpuPackagePowerW ?? 0:F0} W — dGPU veya arka plan kaçağı.";
        }
        else
        {
            message = _state switch
            {
                GuardState.Critical => $"KRİTİK ({temp:F1}°C): CPU Turbo/Boost sınırlandı ({config.CriticalMaxProcessorStatePercent}%).",
                GuardState.Warning => $"UYARI ({temp:F1}°C): Yüksek sıcaklık izleniyor.",
                _ => snapshot.IsCpuPowerCapped45W
                    ? $"Normal ({temp:F1}°C) • 45W STAPM fail-safe aktif"
                    : $"Normal ({temp:F1}°C)"
            };

            if (idleHotGpuActive)
            {
                message += $" • dGPU {snapshot.GpuTempC:F0}°C boşta";
            }
            else if (batteryLeakActive)
            {
                message += $" • Pil {snapshot.BatteryDischargeW:F0}W";
            }
        }

        return new GuardDecision(
            State: effectiveState,
            EmergencyReason: EmergencyReason.None,
            ShouldCapCpuBoost: capBoost,
            ShouldShowEmergencyCountdown: false,
            ShouldHibernateNow: false,
            StatusMessage: message,
            ShouldEnableMaxFan: shouldEnableMaxFan,
            SmartFanLevel: smartFanLevel
        );
    }
}
