using System.Management;

namespace VictusHallGuard.Services.Telemetry;

/// <summary>
/// Single entry point for HP BIOS WMI calls (root\wmi:hpqBIntM, Command 0x20008 unless given).
/// Calls are serialized and have no timeout of their own, so never call this on the UI thread.
/// </summary>
public static class HpBiosWmi
{
    private const string WmiNamespace = @"root\wmi";
    private const uint CommandGaming = 0x20008;
    private static readonly byte[] SecuSign = [0x53, 0x45, 0x43, 0x55]; // "SECU"
    private static readonly object Gate = new();

    /// <summary>Returns the response bytes, or null when the BIOS rejected the call or it failed.</summary>
    public static byte[]? Invoke(uint subCommand, byte[] payload, uint command = CommandGaming, string method = "hpqBIOSInt128")
    {
        lock (Gate)
        {
            try
            {
                using var inClass = new ManagementClass(WmiNamespace, "hpqBDataIn", null);
                using var inData = inClass.CreateInstance();
                inData["Sign"] = SecuSign;
                inData["Command"] = command;
                inData["CommandType"] = subCommand;
                inData["Size"] = (uint)payload.Length;
                inData["hpqBData"] = payload;

                using var searcher = new ManagementObjectSearcher(WmiNamespace, "SELECT * FROM hpqBIntM");
                foreach (ManagementObject instance in searcher.Get())
                {
                    using (instance)
                    {
                        using var inParams = instance.GetMethodParameters(method);
                        inParams["InData"] = inData;
                        using var outParams = instance.InvokeMethod(method, inParams, null);

                        return outParams?["OutData"] is ManagementBaseObject outData && outData["rwReturnCode"] is 0u
                            ? outData["Data"] as byte[] ?? []
                            : null;
                    }
                }
            }
            catch
            {
                // Callers treat null as a failed call.
            }

            return null;
        }
    }
}
