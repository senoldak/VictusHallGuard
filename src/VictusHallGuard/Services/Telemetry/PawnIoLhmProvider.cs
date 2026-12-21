using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.PawnIo;

namespace VictusHallGuard.Services.Telemetry;

public sealed record LhmReading(
    bool IsAvailable,
    bool IsPawnIoInstalled,
    double? CpuTempC,
    double? CpuPackagePowerW,
    double? CpuClockMhz,
    double? CpuLoadPercent
);

/// <summary>
/// Uses LibreHardwareMonitorLib 0.9.6 strictly with the signed PawnIO driver.
/// Never touches legacy WinRing0 and never writes to EC/fan registers.
/// </summary>
public sealed class PawnIoLhmProvider : IDisposable
{
    private Computer? _computer;
    private bool _opened;

    public bool IsPawnIoInstalled
    {
        get
        {
            try
            {
                return PawnIo.IsInstalled;
            }
            catch
            {
                return false;
            }
        }
    }

    public PawnIoLhmProvider()
    {
        TryOpen();
    }

    private void TryOpen()
    {
        if (!IsPawnIoInstalled)
        {
            return;
        }

        try
        {
            _computer = new Computer
            {
                IsCpuEnabled = true,
                IsGpuEnabled = false,        // NVML handles RTX 4060 safely with D3Cold filtering
                IsMotherboardEnabled = false, // Zero-EC-Write & avoid ACPI/HPOmenCap contention
                IsControllerEnabled = false,
                IsMemoryEnabled = false,
                IsNetworkEnabled = false,
                IsStorageEnabled = false,
                IsBatteryEnabled = false,
                IsPsuEnabled = false
            };

            _computer.Open();
            _opened = true;
        }
        catch
        {
            _opened = false;
            DisposeComputer();
        }
    }

    public LhmReading Read()
    {
        bool installed = IsPawnIoInstalled;
        if (!installed)
        {
            return new LhmReading(false, false, null, null, null, null);
        }

        if (!_opened)
        {
            TryOpen();
            if (!_opened || _computer is null)
            {
                return new LhmReading(false, installed, null, null, null, null);
            }
        }

        var computer = _computer;
        if (!_opened || computer is null)
        {
            return new LhmReading(false, installed, null, null, null, null);
        }

        double? cpuTemp = null;
        double? cpuPower = null;
        double? cpuClock = null;
        double? cpuLoad = null;

        try
        {
            foreach (IHardware hardware in computer.Hardware)
            {
                if (hardware.HardwareType != HardwareType.Cpu)
                {
                    continue;
                }

                hardware.Update();

                foreach (ISensor sensor in hardware.Sensors)
                {
                    if (!sensor.Value.HasValue)
                    {
                        continue;
                    }

                    var val = (double)sensor.Value.Value;
                    var name = sensor.Name ?? string.Empty;

                    switch (sensor.SensorType)
                    {
                        case SensorType.Temperature:
                            if (name.Contains("Tctl/Tdie", StringComparison.OrdinalIgnoreCase) ||
                                name.Contains("Core (Tctl/Tdie)", StringComparison.OrdinalIgnoreCase))
                            {
                                cpuTemp = val;
                            }
                            else if (cpuTemp is null && name.Contains("Package", StringComparison.OrdinalIgnoreCase))
                            {
                                cpuTemp = val;
                            }
                            break;

                        case SensorType.Power:
                            if (name.Contains("Package", StringComparison.OrdinalIgnoreCase))
                            {
                                cpuPower = val;
                            }
                            break;

                        case SensorType.Clock:
                            if (name.Contains("Core #1", StringComparison.OrdinalIgnoreCase) ||
                                name.Contains("Core #0", StringComparison.OrdinalIgnoreCase))
                            {
                                cpuClock ??= val;
                            }
                            break;

                        case SensorType.Load:
                            if (name.Equals("CPU Total", StringComparison.OrdinalIgnoreCase))
                            {
                                cpuLoad = val;
                            }
                            break;
                    }
                }
            }

            return new LhmReading(cpuTemp.HasValue || cpuPower.HasValue, installed, cpuTemp, cpuPower, cpuClock, cpuLoad);
        }
        catch
        {
            return new LhmReading(false, installed, null, null, null, null);
        }
    }

    private void DisposeComputer()
    {
        try
        {
            _computer?.Close();
        }
        catch
        {
            // Ignore cleanup errors.
        }
        finally
        {
            _computer = null;
        }
    }

    public void Dispose()
    {
        _opened = false;
        DisposeComputer();
    }
}
