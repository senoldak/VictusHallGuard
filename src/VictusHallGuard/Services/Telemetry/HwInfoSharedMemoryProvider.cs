using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;

namespace VictusHallGuard.Services.Telemetry;

public sealed record HwInfoReading(
    bool IsActive,
    double? CpuTempC,
    double? CpuPackagePowerW,
    double? CpuClockMhz,
    double? CpuLoadPercent,
    double? GpuTempC,
    double? GpuPowerW,
    double? GpuLoadPercent
);

/// <summary>
/// Zero-driver telemetry reader for HWiNFO64 Shared Memory (Global\HWiNFO_SENS_SM2).
/// Preferred when HWiNFO64 is running because it requires no kernel driver in this process
/// and is 100% compatible with Riot Vanguard / EAC / HVCI.
/// </summary>
public sealed class HwInfoSharedMemoryProvider
{
    private const string SharedMemoryName = @"Global\HWiNFO_SENS_SM2";
    private const uint ExpectedSignature = 0x53695748; // "HWiS"

    private const uint SensorTypeTemp = 1;
    private const uint SensorTypePower = 5;
    private const uint SensorTypeClock = 6;
    private const uint SensorTypeUsage = 7;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct HwInfoHeader
    {
        public uint Signature;
        public uint Version;
        public uint Revision;
        public long PollTime;
        public uint OffsetOfSensorSection;
        public uint SizeOfSensorElement;
        public uint NumSensorElements;
        public uint OffsetOfReadingSection;
        public uint SizeOfReadingElement;
        public uint NumReadingElements;
    }

    public HwInfoReading Read()
    {
        try
        {
            using var mmf = MemoryMappedFile.OpenExisting(SharedMemoryName, MemoryMappedFileRights.Read);
            using var accessor = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);

            accessor.Read(0, out HwInfoHeader header);
            if (header.Signature != ExpectedSignature || header.NumReadingElements == 0 || header.SizeOfReadingElement < 300)
            {
                return Empty();
            }

            double? cpuTemp = null;
            double? cpuPower = null;
            double? cpuClock = null;
            double? cpuLoad = null;
            double? gpuTemp = null;
            double? gpuPower = null;
            double? gpuLoad = null;

            var labelBytes = new byte[128];
            var maxCount = Math.Min(header.NumReadingElements, 4096u);

            for (uint i = 0; i < maxCount; i++)
            {
                long offset = header.OffsetOfReadingSection + (long)i * header.SizeOfReadingElement;
                uint readingType = accessor.ReadUInt32(offset);
                // Layout: type(4), sensorIdx(4), readingId(4), szLabelOrig(128), szLabelUser(128), szUnit(16), value(8)
                accessor.ReadArray(offset + 12, labelBytes, 0, 128);
                string label = ReadNullTerminatedAscii(labelBytes);
                double value = accessor.ReadDouble(offset + 284);

                if (readingType == SensorTypeTemp)
                {
                    if (label.Contains("Tctl/Tdie", StringComparison.OrdinalIgnoreCase) ||
                        label.Contains("CPU (Tctl/Tdie)", StringComparison.OrdinalIgnoreCase))
                    {
                        cpuTemp = value;
                    }
                    else if (cpuTemp is null && label.Contains("CPU", StringComparison.OrdinalIgnoreCase) &&
                             (label.Contains("Package", StringComparison.OrdinalIgnoreCase) || label.Contains("Die", StringComparison.OrdinalIgnoreCase)))
                    {
                        cpuTemp = value;
                    }
                    else if (gpuTemp is null && label.Equals("GPU Temperature", StringComparison.OrdinalIgnoreCase))
                    {
                        gpuTemp = value;
                    }
                }
                else if (readingType == SensorTypePower)
                {
                    if (label.Contains("CPU Package Power", StringComparison.OrdinalIgnoreCase))
                    {
                        cpuPower = value;
                    }
                    else if (gpuPower is null && label.Contains("GPU Power", StringComparison.OrdinalIgnoreCase))
                    {
                        gpuPower = value;
                    }
                }
                else if (readingType == SensorTypeClock)
                {
                    if (cpuClock is null && label.Contains("Core 0 Clock", StringComparison.OrdinalIgnoreCase))
                    {
                        cpuClock = value;
                    }
                }
                else if (readingType == SensorTypeUsage)
                {
                    if (label.Equals("Total CPU Usage", StringComparison.OrdinalIgnoreCase))
                    {
                        cpuLoad = value;
                    }
                    else if (gpuLoad is null && label.Equals("GPU Core Load", StringComparison.OrdinalIgnoreCase))
                    {
                        gpuLoad = value;
                    }
                }
            }

            return new HwInfoReading(true, cpuTemp, cpuPower, cpuClock, cpuLoad, gpuTemp, gpuPower, gpuLoad);
        }
        catch
        {
            return Empty();
        }
    }

    private static HwInfoReading Empty() =>
        new(false, null, null, null, null, null, null, null);

    private static string ReadNullTerminatedAscii(byte[] buffer)
    {
        int len = Array.IndexOf(buffer, (byte)0);
        if (len < 0) len = buffer.Length;
        return Encoding.ASCII.GetString(buffer, 0, len).Trim();
    }
}
