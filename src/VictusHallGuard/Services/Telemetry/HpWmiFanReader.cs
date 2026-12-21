using System.Management;

namespace VictusHallGuard.Services.Telemetry;

public sealed record FanRpmReading(int? CpuFanRpm, int? GpuFanRpm);

/// <summary>
/// Strictly READ-ONLY HP BIOS WMI fan speed reader (hpqBIntM, Command 0x20008, Type 0x2D).
/// Never invokes write commands (0x2E), respects 4-byte padding rule, throttles queries
/// to >=4s intervals, and never polls while the main window is hidden in tray.
/// </summary>
public sealed class HpWmiFanReader
{
    private const string WmiNamespace = @"root\wmi";
    private const uint CommandGaming = 0x20008;
    private const uint SubCommandGetFanLevelReadOnly = 0x2D;
    private static readonly byte[] SecuSign = [0x53, 0x45, 0x43, 0x55]; // "SECU"
    private static readonly byte[] EmptyPaddedPayload = [0x00, 0x00, 0x00, 0x00];

    private DateTimeOffset _lastPollUtc = DateTimeOffset.MinValue;
    private FanRpmReading _cached = new(null, null);
    private int _consecutiveFailures;

    public FanRpmReading ReadThrottled(DateTimeOffset now, bool allowQuery)
    {
        if (!allowQuery || _consecutiveFailures >= 5)
        {
            return _cached;
        }

        if ((now - _lastPollUtc).TotalSeconds < 4.0)
        {
            return _cached;
        }

        _lastPollUtc = now;

        try
        {
            using var inClass = new ManagementClass(WmiNamespace, "hpqBDataIn", null);
            using var inData = inClass.CreateInstance();
            inData["Sign"] = SecuSign;
            inData["Command"] = CommandGaming;
            inData["CommandType"] = SubCommandGetFanLevelReadOnly;
            inData["Size"] = (uint)EmptyPaddedPayload.Length;
            inData["Data"] = EmptyPaddedPayload;

            using var searcher = new ManagementObjectSearcher(WmiNamespace, "SELECT * FROM hpqBIntM");
            foreach (ManagementObject instance in searcher.Get())
            {
                using (instance)
                {
                    using var inParams = instance.GetMethodParameters("hpqBIOSInt128");
                    inParams["InData"] = inData;
                    using var outParams = instance.InvokeMethod("hpqBIOSInt128", inParams, null);

                    if (outParams?["OutData"] is ManagementBaseObject outData)
                    {
                        uint rwReturnCode = outData["rwReturnCode"] is uint rc ? rc : 1u;
                        if (rwReturnCode == 0 && outData["Data"] is byte[] resp && resp.Length >= 2)
                        {
                            int? cpuRpm = ParseFanByteToRpm(resp[0]);
                            int? gpuRpm = ParseFanByteToRpm(resp[1]);
                            _cached = new FanRpmReading(cpuRpm, gpuRpm);
                            _consecutiveFailures = 0;
                            return _cached;
                        }
                    }

                    break;
                }
            }

            _consecutiveFailures++;
        }
        catch
        {
            _consecutiveFailures++;
        }

        return _cached;
    }

    private static int? ParseFanByteToRpm(byte raw)
    {
        // HP Omen/Victus 0x2D returns fan speed in 100 RPM units (0..80 => 0..8000 RPM).
        int rpm = raw * 100;
        return rpm is >= 0 and <= 8000 ? rpm : null;
    }
}
