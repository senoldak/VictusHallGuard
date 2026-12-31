namespace VictusHallGuard.Services.Guard;

public enum BiosTransition
{
    None,
    Engaged,
    Restored,
    Faulted
}

/// <summary>
/// Drives one two-state HP BIOS setting: engages it, refreshes it every 75s, and hands it back.
/// BIOS calls run in order on a background thread so a stuck call cannot stall the thermal guard.
/// Public members must be called from one thread.
/// </summary>
public abstract class HpBiosToggle : IDisposable
{
    private const double KeepAliveIntervalSeconds = 75.0;
    private const double RetryCooldownSeconds = 60.0;
    private const double StallSeconds = 30.0;
    private const int MaxConsecutiveFailures = 3;
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(2);

    private readonly Func<bool, CancellationToken, bool> _apply;
    private DateTimeOffset _lastKeepAliveUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _retryAfterUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _pendingSinceUtc;
    private Task<bool>? _pending;
    private CancellationTokenSource _superseded = new();
    private bool _pendingEngage;
    private bool _needsRestore;
    private bool _stallReported;
    private int _consecutiveFailures;
    private bool _disposed;

    /// <param name="apply">Engages or restores the setting and returns whether that is confirmed.</param>
    /// <param name="restoreFirst">Restore once at startup, in case a crash left the setting engaged.</param>
    protected HpBiosToggle(Func<bool, CancellationToken, bool> apply, bool restoreFirst)
    {
        _apply = apply;
        _needsRestore = restoreFirst;
    }

    public bool IsActive { get; private set; }
    /// <summary>True while the hardware may still hold a state this app requested.</summary>
    public bool NeedsRestore => _needsRestore;
    public bool IsBusy => _pending is { IsCompleted: false };

    /// <summary>True when the engaged setting has changed and must be sent again without waiting for the refresh.</summary>
    protected virtual bool IsOutdated => false;

    /// <summary>Tells the call in progress to stop waiting for confirmation.</summary>
    protected void Supersede() => _superseded.Cancel();

    /// <summary>
    /// Moves the hardware toward the requested state without blocking.
    /// Returns the transition confirmed since the previous call, for event logging.
    /// </summary>
    public BiosTransition Sync(bool shouldEngage, DateTimeOffset nowUtc)
    {
        if (_disposed)
        {
            return BiosTransition.None;
        }

        var transition = Harvest(nowUtc);
        if (_pending is not null || nowUtc < _retryAfterUtc)
        {
            return transition;
        }

        bool keepAliveDue = (nowUtc - _lastKeepAliveUtc).TotalSeconds >= KeepAliveIntervalSeconds;
        if (shouldEngage ? !IsActive || keepAliveDue || IsOutdated : _needsRestore)
        {
            Start(shouldEngage, nowUtc);
        }

        return transition;
    }

    /// <summary>
    /// Hands control back to the BIOS default, waiting at most <paramref name="timeout"/>.
    /// Returns false if that was not confirmed in time; the next Sync calls then follow up.
    /// </summary>
    public bool Restore(TimeSpan timeout)
    {
        if (_disposed || !_needsRestore)
        {
            return true;
        }

        var now = DateTimeOffset.UtcNow;
        Start(engage: false, now);
        try
        {
            _pending!.Wait(timeout);
        }
        catch (AggregateException)
        {
            // Harvest counts it as a failure.
        }

        return Harvest(now) == BiosTransition.Restored;
    }

    private void Start(bool engage, DateTimeOffset nowUtc)
    {
        _superseded.Cancel();
        _superseded = new CancellationTokenSource();
        var token = _superseded.Token;

        // Chaining keeps BIOS writes in request order even if an earlier call is still running.
        _pending = _pending is null
            ? Task.Run(() => _apply(engage, token))
            : _pending.ContinueWith(_ => _apply(engage, token), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        _pendingEngage = engage;
        _needsRestore = true; // Even an unconfirmed engage may have reached the hardware.
        _pendingSinceUtc = nowUtc;
        _stallReported = false;
    }

    private BiosTransition Harvest(DateTimeOffset nowUtc)
    {
        if (_pending is null)
        {
            return BiosTransition.None;
        }

        if (!_pending.IsCompleted)
        {
            if (_stallReported || (nowUtc - _pendingSinceUtc).TotalSeconds < StallSeconds)
            {
                return BiosTransition.None;
            }

            _stallReported = true;
            return Fault();
        }

        bool ok = _pending.IsCompletedSuccessfully && _pending.Result;
        _ = _pending.Exception; // Observe, so a faulted call is only counted as a failure.
        _pending = null;

        if (!ok)
        {
            if (++_consecutiveFailures < MaxConsecutiveFailures)
            {
                return BiosTransition.None;
            }

            _consecutiveFailures = 0;
            _retryAfterUtc = nowUtc.AddSeconds(RetryCooldownSeconds);
            return Fault();
        }

        _consecutiveFailures = 0;
        if (!_pendingEngage)
        {
            IsActive = false;
            _needsRestore = false;
            return BiosTransition.Restored;
        }

        _lastKeepAliveUtc = nowUtc;
        if (IsActive)
        {
            return BiosTransition.None;
        }

        IsActive = true;
        return BiosTransition.Engaged;
    }

    private BiosTransition Fault()
    {
        // The engaged state is no longer confirmed, so stop claiming it. _needsRestore stays set either way,
        // so Sync keeps trying to hand control back once it is no longer wanted.
        if (_pendingEngage)
        {
            IsActive = false;
        }

        return BiosTransition.Faulted;
    }

    public void Dispose()
    {
        if (_disposed) return;
        Restore(DisposeTimeout);
        _disposed = true;
    }
}
