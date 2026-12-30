using VictusHallGuard.Services.Telemetry;

namespace VictusHallGuard.Services.Guard;

/// <summary>
/// Opt-in HP BIOS Max Fan controller. Follows the Linux hp-wmi sequence for 8BD4: 0x10 enters
/// user-defined fan mode, then 0x27(1) engages, or 0x27(0) + 0x2E{0,0} returns to BIOS Auto.
/// Measured on 8BD4: without 0x10 the BIOS accepts 0x27 but the fans stay at 0 RPM.
/// The 75s refresh matters because hp-wmi documents a ~120s timeout of user-defined mode. Never rely
/// on that timeout to release the fans: on 8BD4 they were still at Max Fan minutes later.
/// </summary>
public sealed class HpWmiFanController : HpBiosToggle
{
    private const uint SubCommandUserDefinedMode = 0x10;
    private const uint SubCommandSetMaxFan = 0x27;
    private const uint SubCommandSetFanLevel = 0x2E;
    private const uint SubCommandGetFanLevel = 0x2D;
    private const byte ConfirmedLevel = 40; // x100 RPM; 8BD4 reaches 58/61 at Max Fan.

    /// <param name="setMaxFan">Switches Max Fan on or off and returns whether that is confirmed.</param>
    /// <param name="restoreFirst">Hand the fans back once at startup, in case a crash left Max Fan on.</param>
    public HpWmiFanController(Func<bool, CancellationToken, bool>? setMaxFan = null, bool restoreFirst = false)
        : base(setMaxFan ?? ((on, superseded) => SendFanCommands(on, (sub, data) => HpBiosWmi.Invoke(sub, data), superseded)), restoreFirst)
    {
    }

    public bool IsMaxFanActive => IsActive;

    public bool RestoreAutoFan(TimeSpan timeout) => Restore(timeout);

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
}
