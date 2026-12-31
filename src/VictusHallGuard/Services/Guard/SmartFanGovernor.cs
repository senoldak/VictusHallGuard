namespace VictusHallGuard.Services.Guard;

/// <summary>
/// Finds the lowest fan level that holds the temperature near 70°C. Pure and deterministic.
/// Levels are in 100 RPM units; 0 leaves the fans to the BIOS. Inputs are smoothed, so one odd
/// sample cannot move the fans, and a step waits until the previous one stops helping.
/// </summary>
public sealed class SmartFanGovernor
{
    public const int MinLevel = 20;
    public const int MaxLevel = 50;
    /// <summary>Small enough that one step moves the temperature less than the 66-72°C dead band.</summary>
    public const int LevelStep = 2;
    public const int PowerJumpStep = 4;
    public const int FastStep = 10;

    public const double StartTempC = 65.0;
    public const double StopTempC = 58.0;
    public const double RaiseAboveC = 72.0;
    public const double RaiseFastAboveC = 78.0;
    public const double LowerBelowC = 66.0;

    private const double RaiseIntervalSeconds = 10.0;
    private const double LowerIntervalSeconds = 30.0;
    private const double StopSeconds = 60.0;
    private const double FastTauSeconds = 8.0;
    private const double SlowTauSeconds = 60.0;
    private const double PowerJumpW = 10.0;

    private DateTimeOffset? _lastSample;
    private DateTimeOffset _lastStep;
    private DateTimeOffset? _coolSince;
    private double _temp;
    private double _tempAtLastStep;
    private double? _power;
    private double _usualPower;

    public int Level { get; private set; }

    public void Reset()
    {
        Level = 0;
        _lastSample = null;
        _coolSince = null;
        _power = null;
    }

    /// <summary>Continues from the top level, for when full speed hands over.</summary>
    public void ResumeFromTop(DateTimeOffset now)
    {
        Reset();
        SetLevel(MaxLevel, now);
        _tempAtLastStep = double.MaxValue; // No earlier step to compare with.
    }

    public int Update(double tempC, double? powerW, DateTimeOffset now)
    {
        double dt = _lastSample is { } last ? Math.Max(0, (now - last).TotalSeconds) : double.PositiveInfinity;
        _lastSample = now;
        _temp = Smooth(_temp, tempC, dt, FastTauSeconds);
        bool powerJumped = TrackPower(powerW, dt);

        if (Level == 0)
        {
            if (_temp >= StartTempC)
            {
                SetLevel(MinLevel, now);
            }

            return Level;
        }

        double sinceStep = (now - _lastStep).TotalSeconds;
        if (sinceStep >= RaiseIntervalSeconds)
        {
            bool stillHot = _temp > RaiseAboveC && _temp >= _tempAtLastStep - 0.5;
            if (stillHot || (powerJumped && _temp >= LowerBelowC))
            {
                if (powerJumped)
                {
                    _usualPower = _power!.Value; // One jump earns one step.
                }

                SetLevel(Level + (_temp > RaiseFastAboveC ? FastStep : powerJumped ? PowerJumpStep : LevelStep), now);
                return Level;
            }
        }

        if (Level > MinLevel && sinceStep >= LowerIntervalSeconds
            && _temp < LowerBelowC && _temp <= _tempAtLastStep + 0.5)
        {
            SetLevel(Level - LevelStep, now);
        }

        if (Level > MinLevel || _temp > StopTempC)
        {
            _coolSince = null;
        }
        else if ((now - (_coolSince ??= now)).TotalSeconds >= StopSeconds)
        {
            Level = 0;
            _coolSince = null;
        }

        return Level;
    }

    private void SetLevel(int level, DateTimeOffset now)
    {
        Level = Math.Clamp(level, MinLevel, MaxLevel);
        _lastStep = now;
        _tempAtLastStep = _temp;
        _coolSince = null;
    }

    private bool TrackPower(double? powerW, double dt)
    {
        if (powerW is not { } watts)
        {
            _power = null;
            return false;
        }

        if (_power is not { } previous)
        {
            _power = _usualPower = watts;
            return false;
        }

        _power = Smooth(previous, watts, dt, FastTauSeconds);
        _usualPower = Smooth(_usualPower, watts, dt, SlowTauSeconds);
        return _power - _usualPower >= PowerJumpW;
    }

    private static double Smooth(double current, double sample, double dt, double tau) =>
        current * Math.Exp(-dt / tau) + sample * (1 - Math.Exp(-dt / tau));
}
