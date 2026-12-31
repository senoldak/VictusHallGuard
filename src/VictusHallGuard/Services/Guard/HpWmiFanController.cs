using VictusHallGuard.Services.Telemetry;

namespace VictusHallGuard.Services.Guard;

/// <summary>
/// HP BIOS fan controller for the smart fan and Automatic Max Fan. Follows the Linux hp-wmi sequence for 8BD4: 0x10 enters
/// user-defined fan mode, then 0x27(1) engages Max Fan, 0x2E{n,n} holds n x 100 RPM, or
/// 0x27(0) + 0x2E{0,0} returns to BIOS Auto.
/// Measured on 8BD4: without 0x10 the BIOS accepts 0x27 but the fans stay at 0 RPM.
/// The 75s refresh matters because hp-wmi documents a ~120s timeout of user-defined mode. Never rely
/// on that timeout to release the fans: on 8BD4 they were still at Max Fan minutes later.
/// </summary>
public sealed class HpWmiFanController : HpBiosToggle
{
    /// <summary>Target that leaves the fans to the BIOS.</summary>
    public const int Auto = 0;
    /// <summary>Target for Max Fan. Any other value is a speed in 100 RPM units.</summary>
    public const int Max = 255;

    private const uint SubCommandUserDefinedMode = 0x10;
    private const uint SubCommandSetMaxFan = 0x27;
    private const uint SubCommandSetFanLevel = 0x2E;
    private const uint SubCommandGetFanLevel = 0x2D;
    private const byte ConfirmedMaxLevel = 40; // x100 RPM; 8BD4 reaches 58/61 at Max Fan.
    private const int LevelTolerance = 5;

    private readonly Link _link;

    /// <param name="setFans">Moves the fans to a target and returns whether that is confirmed.</param>
    /// <param name="restoreFirst">Hand the fans back once at startup, in case a crash left them engaged.</param>
    public HpWmiFanController(Func<int, CancellationToken, bool>? setFans = null, bool restoreFirst = false)
        : this(new Link(setFans ?? ((target, superseded) => SendFanCommands(target, (sub, data) => HpBiosWmi.Invoke(sub, data), superseded))), restoreFirst)
    {
    }

    private HpWmiFanController(Link link, bool restoreFirst)
        : base(link.Apply, restoreFirst)
    {
        _link = link;
    }

    public bool IsMaxFanActive => IsActive && _link.Applied == Max;

    /// <summary>The held speed in 100 RPM units, or 0 at Max Fan and BIOS Auto.</summary>
    public int ActiveLevel => IsActive && _link.Applied != Max ? _link.Applied : 0;

    protected override bool IsOutdated => _link.Applied != _link.Target;

    public BiosTransition Sync(int target, DateTimeOffset nowUtc)
    {
        if (target == Max && _link.Target != Max && IsBusy)
        {
            Supersede(); // Full speed must not wait for a slower level to be confirmed.
        }

        _link.Target = target;
        return Sync(target != Auto, nowUtc);
    }

    public bool RestoreAutoFan(TimeSpan timeout) => Restore(timeout);

    /// <summary>
    /// Engaging succeeds only once both fans are measured at speed; restoring succeeds when the
    /// BIOS accepts every step. Cancelling stops the spin-up wait, not a BIOS call in progress.
    /// </summary>
    public static bool SendFanCommands(
        int target, Func<uint, byte[], byte[]?> invoke, CancellationToken superseded, int spinUpPolls = 30, int pollMs = 500)
    {
        if (invoke(SubCommandUserDefinedMode, [0x00, 0x00, 0x00, 0x00]) is null)
        {
            return false;
        }

        if (target == Max)
        {
            return invoke(SubCommandSetMaxFan, [0x01, 0x00, 0x00, 0x00]) is not null
                && WaitForSpeed(ConfirmedMaxLevel, invoke, superseded, spinUpPolls, pollMs);
        }

        byte level = (byte)target;
        bool offOk = invoke(SubCommandSetMaxFan, [0x00, 0x00, 0x00, 0x00]) is not null;
        bool levelOk = invoke(SubCommandSetFanLevel, [level, level, 0x00, 0x00]) is not null;
        return offOk && levelOk
            && (target == Auto || WaitForSpeed(target - LevelTolerance, invoke, superseded, spinUpPolls, pollMs));
    }

    private static bool WaitForSpeed(
        int minimum, Func<uint, byte[], byte[]?> invoke, CancellationToken superseded, int polls, int pollMs)
    {
        for (int i = 0; i < polls; i++)
        {
            if (invoke(SubCommandGetFanLevel, [0x00, 0x00, 0x00, 0x00]) is { Length: >= 2 } level &&
                Math.Min(level[0], level[1]) >= minimum)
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

    /// <summary>Carries the wanted target to the background call and the confirmed one back.</summary>
    private sealed class Link(Func<int, CancellationToken, bool> setFans)
    {
        public volatile int Target;
        public volatile int Applied;

        public bool Apply(bool engage, CancellationToken superseded)
        {
            int target = engage ? Target : Auto;
            bool ok = setFans(target, superseded);
            if (ok)
            {
                Applied = target;
            }

            return ok;
        }
    }
}
