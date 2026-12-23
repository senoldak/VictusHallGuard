namespace VictusHallGuard.Services.Telemetry;

public sealed record FanRpmReading(int? CpuFanRpm, int? GpuFanRpm);

/// <summary>
/// Strictly READ-ONLY HP BIOS WMI fan speed reader (Type 0x2D).
/// Never invokes write commands, respects the 4-byte padding rule, throttles queries
/// to >=4s intervals, and never polls while the main window is hidden in tray.
/// Queries run in the background; readings older than the stale limit are dropped.
/// </summary>
public sealed class HpWmiFanReader
{
    private const uint SubCommandGetFanLevelReadOnly = 0x2D;
    private const double PollIntervalSeconds = 4.0;
    private const double FailedPollIntervalSeconds = 60.0;
    private const double StaleAfterSeconds = 20.0;
    private const int MaxConsecutiveFailures = 5;

    private static readonly FanRpmReading Unknown = new(null, null);

    private readonly Func<byte[]?> _query;
    private DateTimeOffset _lastPollUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastSuccessUtc = DateTimeOffset.MinValue;
    private FanRpmReading _cached = Unknown;
    private int _consecutiveFailures;
    private Task<byte[]?>? _pending;

    public HpWmiFanReader(Func<byte[]?>? query = null)
    {
        _query = query ?? (() => HpBiosWmi.Invoke(SubCommandGetFanLevelReadOnly, [0x00, 0x00, 0x00, 0x00]));
    }

    public bool IsBusy => _pending is { IsCompleted: false };

    public FanRpmReading ReadThrottled(DateTimeOffset now, bool allowQuery)
    {
        if (_pending is { IsCompleted: true })
        {
            Harvest(_pending);
            _pending = null;
        }

        double interval = _consecutiveFailures >= MaxConsecutiveFailures ? FailedPollIntervalSeconds : PollIntervalSeconds;
        if (allowQuery && _pending is null && (now - _lastPollUtc).TotalSeconds >= interval)
        {
            _lastPollUtc = now;
            _pending = Task.Run(_query);
        }

        return (now - _lastSuccessUtc).TotalSeconds <= StaleAfterSeconds ? _cached : Unknown;
    }

    private void Harvest(Task<byte[]?> completed)
    {
        if (completed.IsCompletedSuccessfully && completed.Result is { Length: >= 2 } resp)
        {
            _cached = new FanRpmReading(ParseFanByteToRpm(resp[0]), ParseFanByteToRpm(resp[1]));
            _lastSuccessUtc = _lastPollUtc;
            _consecutiveFailures = 0;
        }
        else
        {
            _ = completed.Exception; // Observe, so a faulted query is only counted as a failure.
            _consecutiveFailures++;
        }
    }

    private static int? ParseFanByteToRpm(byte raw)
    {
        // HP Omen/Victus 0x2D returns fan speed in 100 RPM units (0..80 => 0..8000 RPM).
        int rpm = raw * 100;
        return rpm <= 8000 ? rpm : null;
    }
}
