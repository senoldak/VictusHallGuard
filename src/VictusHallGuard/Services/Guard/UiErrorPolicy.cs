namespace VictusHallGuard.Services.Guard;

public enum UiErrorAction
{
    Continue,
    Restart
}

/// <summary>
/// Decides how to survive UI errors so that thermal protection keeps running. Isolated errors are
/// ignored; a burst restarts the app, but never soon after launch, which would cause a restart loop.
/// </summary>
public sealed class UiErrorPolicy(DateTimeOffset startedAtUtc)
{
    public const int BurstCount = 5;
    public static readonly TimeSpan BurstWindow = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MinUptimeForRestart = TimeSpan.FromMinutes(10);

    private readonly Queue<DateTimeOffset> _recent = new();

    /// <summary>Records an error. <paramref name="shouldLog"/> is false for repeats within a burst.</summary>
    public UiErrorAction Record(DateTimeOffset nowUtc, out bool shouldLog)
    {
        while (_recent.TryPeek(out var oldest) && nowUtc - oldest > BurstWindow)
        {
            _recent.Dequeue();
        }

        shouldLog = _recent.Count < BurstCount;
        if (shouldLog)
        {
            _recent.Enqueue(nowUtc);
        }

        return _recent.Count >= BurstCount && nowUtc - startedAtUtc >= MinUptimeForRestart
            ? UiErrorAction.Restart
            : UiErrorAction.Continue;
    }
}
