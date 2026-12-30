using VictusHallGuard.Services.Telemetry;

namespace VictusHallGuard.Services.Guard;

/// <summary>
/// Opt-in battery charge limit through the HP BIOS charge-inhibit switch (CommandType 0x2B).
/// Measured on 8BD4 (BIOS F.31): inhibit drops the charge rate to 0 W while AC stays online,
/// and charging restarts about 25s after Auto. The BIOS has no percentage limit of its own,
/// so the limit only holds while this app runs. The periodic refresh reads the mode back and
/// writes again only if it was lost, for example in sleep.
/// </summary>
public sealed class HpChargeLimiter : HpBiosToggle
{
    public const int StopPercent = 80;
    public const int ResumePercent = 75;

    private const uint CommandRead = 0x01;
    private const uint CommandWrite = 0x02;
    private const uint SubCommandChargeMode = 0x2B;
    private const byte ModeAuto = 0x00;
    private const byte ModeInhibit = 0x05;

    private bool _stopCharging;

    public HpChargeLimiter(Func<bool, CancellationToken, bool>? setInhibit = null, bool restoreFirst = false)
        : base(setInhibit ?? ((inhibit, _) => SendChargeCommand(inhibit, InvokeBios)), restoreFirst)
    {
    }

    /// <summary>Ignore the limit until the battery reaches 100% once.</summary>
    public bool FullChargeRequested { get; set; }

    public BiosTransition Sync(bool enabled, int? batteryPercent, DateTimeOffset nowUtc)
    {
        if (!enabled || batteryPercent >= 100)
        {
            FullChargeRequested = false;
        }

        if (!enabled || FullChargeRequested || batteryPercent <= ResumePercent)
        {
            _stopCharging = false;
        }
        else if (batteryPercent >= StopPercent)
        {
            _stopCharging = true;
        }

        return Sync(_stopCharging, nowUtc);
    }

    /// <summary>Writes only when the mode differs, and succeeds only when the readback confirms it.</summary>
    public static bool SendChargeCommand(bool inhibit, Func<uint, byte[], byte[]?> invoke)
    {
        bool Confirmed() => invoke(CommandRead, [0x00, 0x00, 0x00, 0x00]) is { Length: > 0 } mode && Matches(mode[0], inhibit);

        return Confirmed()
            || (invoke(CommandWrite, [0x00, inhibit ? ModeInhibit : ModeAuto, 0x00, 0x00]) is not null && Confirmed());
    }

    // Inhibit reads back as 05 on 8BD4 and as 04 on other HP boards; 03 is a slow-charge hold.
    private static bool Matches(byte mode, bool inhibit) =>
        inhibit ? mode is 0x04 or 0x05 : mode is not (0x03 or 0x04 or 0x05);

    private static byte[]? InvokeBios(uint command, byte[] payload) =>
        HpBiosWmi.Invoke(SubCommandChargeMode, payload, command, "hpqBIOSInt4");
}
