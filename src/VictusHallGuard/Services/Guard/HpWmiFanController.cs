using VictusHallGuard.Services.Telemetry;

namespace VictusHallGuard.Services.Guard;

public enum FanTransition
{
    None,
    Engaged,
    Restored,
    Faulted
}

/// <summary>
/// Opt-in HP BIOS Max Fan controller. Follows the Linux hp-wmi sequence for 8BD4: 0x10 enters
/// user-defined fan mode, then 0x27(1) engages, or 0x27(0) + 0x2E{0,0} returns to BIOS Auto.
/// Measured on 8BD4: without 0x10 the BIOS accepts 0x27 but the fans stay at 0 RPM.
/// Refreshes every 75s because hp-wmi documents a ~120s timeout of user-defined mode. Never rely
/// on that timeout to release the fans: on 8BD4 they were still at Max Fan minutes later.
/// BIOS calls run in order on a background thread so a stuck call cannot stall the thermal guard.
/// Public members must be called from one thread.
/// </summary>
public sealed class HpWmiFanController : IDisposable
{
    private const uint SubCommandUserDefinedMode = 0x10;
    private const uint SubCommandSetMaxFan = 0x27;
    private const uint SubCommandSetFanLevel = 0x2E;
    private const uint SubCommandGetFanLevel = 0x2D;
    private const byte ConfirmedLevel = 40; // x100 RPM; 8BD4 reaches 58/61 at Max Fan.
    private const double KeepAliveIntervalSeconds = 75.0;
    private const double RetryCooldownSeconds = 60.0;
    private const double StallSeconds = 30.0;
    private const int MaxConsecutiveFailures = 3;
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(2);

    private readonly Func<bool, CancellationToken, bool> _setMaxFan;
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

    /// <param name="setMaxFan">Switches Max Fan on or off and returns whether that is confirmed.</param>
    /// <param name="restoreFirst">Hand the fans back once at startup, in case a crash left Max Fan on.</param>
    public HpWmiFanController(Func<bool, CancellationToken, bool>? setMaxFan = null, bool restoreFirst = false)
    {
        _needsRestore = restoreFirst;
        _setMaxFan = setMaxFan ?? ((on, superseded) => SendFanCommands(on, HpBiosWmi.Invoke, superseded));
    }

    /// <summary>
    /// Engaging succeeds only once both fans are measured at speed; restoring succeeds when the
    /// BIOS accepts every step. Cancelling stops the spin-up wait, not a BIOS call in progress.
    /// </summary>
    public static bool SendFanCommands(
        bool engage, Func<uint, byte[], byte[]?> invoke, CancellationToken superseded, int spinUpPolls = 30, int pollMs = 500)
    {
        if (invoke(SubCommandUserDefinedMode, [0x00, 0x00, 0x00, 0x00]) is null)
        {
            return false;
        }

        if (!engage)
        {
            bool offOk = invoke(SubCommandSetMaxFan, [0x00, 0x00, 0x00, 0x00]) is not null;
            bool autoOk = invoke(SubCommandSetFanLevel, [0x00, 0x00, 0x00, 0x00]) is not null;
            return offOk && autoOk;
        }

        if (invoke(SubCommandSetMaxFan, [0x01, 0x00, 0x00, 0x00]) is null)
        {
            return false;
        }

        for (int i = 0; i < spinUpPolls; i++)
        {
            if (invoke(SubCommandGetFanLevel, [0x00, 0x00, 0x00, 0x00]) is { Length: >= 2 } level &&
                Math.Min(level[0], level[1]) >= ConfirmedLevel)
            {
                return true;
            }

            if (superseded.WaitHandle.WaitOne(pollMs))
            {
                return false;
            }
        }

        return false;
    }

    public bool IsMaxFanActive { get; private set; }
    public bool IsBusy => _pending is { IsCompleted: false };

    /// <summary>
    /// Moves hardware fan state toward the guard decision without blocking.
    /// Returns the transition confirmed since the previous call, for event logging.
    /// </summary>
    public FanTransition Sync(bool shouldEnableMaxFan, DateTimeOffset nowUtc)
    {
        if (_disposed)
        {
            return FanTransition.None;
        }

        var transition = Harvest(nowUtc);
        if (_pending is not null || nowUtc < _retryAfterUtc)
        {
            return transition;
        }

        bool keepAliveDue = (nowUtc - _lastKeepAliveUtc).TotalSeconds >= KeepAliveIntervalSeconds;
        if (shouldEnableMaxFan ? !IsMaxFanActive || keepAliveDue : _needsRestore)
        {
            Start(shouldEnableMaxFan, nowUtc);
        }

        return transition;
    }

    /// <summary>
    /// Hands fan control back to BIOS Auto, waiting at most <paramref name="timeout"/>.
    /// Returns false if that was not confirmed in time; the next Sync calls then follow up.
    /// </summary>
    public bool RestoreAutoFan(TimeSpan timeout)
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

        return Harvest(now) == FanTransition.Restored;
    }

    private void Start(bool engage, DateTimeOffset nowUtc)
    {
        _superseded.Cancel();
        _superseded = new CancellationTokenSource();
        var token = _superseded.Token;

        // Chaining keeps BIOS writes in request order even if an earlier call is still running.
        _pending = _pending is null
            ? Task.Run(() => _setMaxFan(engage, token))
            : _pending.ContinueWith(_ => _setMaxFan(engage, token), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        _pendingEngage = engage;
        _needsRestore = true; // Even an unconfirmed engage may have reached the hardware.
        _pendingSinceUtc = nowUtc;
        _stallReported = false;
    }

    private FanTransition Harvest(DateTimeOffset nowUtc)
    {
        if (_pending is null)
        {
            return FanTransition.None;
        }

        if (!_pending.IsCompleted)
        {
            if (_stallReported || (nowUtc - _pendingSinceUtc).TotalSeconds < StallSeconds)
            {
                return FanTransition.None;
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
                return FanTransition.None;
            }

            _consecutiveFailures = 0;
            _retryAfterUtc = nowUtc.AddSeconds(RetryCooldownSeconds);
            return Fault();
        }

        _consecutiveFailures = 0;
        if (!_pendingEngage)
        {
            IsMaxFanActive = false;
            _needsRestore = false;
            return FanTransition.Restored;
        }

        _lastKeepAliveUtc = nowUtc;
        if (IsMaxFanActive)
        {
            return FanTransition.None;
        }

        IsMaxFanActive = true;
        return FanTransition.Engaged;
    }

    private FanTransition Fault()
    {
        // Max Fan is no longer confirmed, so stop claiming it. _needsRestore stays set either way,
        // so Sync keeps trying to hand control back once cooling is no longer wanted.
        if (_pendingEngage)
        {
            IsMaxFanActive = false;
        }

        return FanTransition.Faulted;
    }

    public void Dispose()
    {
        if (_disposed) return;
        RestoreAutoFan(DisposeTimeout);
        _disposed = true;
    }
}
