using System.Runtime.InteropServices;

namespace VictusHallGuard.Services.Telemetry;

public sealed record NvmlGpuReading(double? TempC, double? PowerW, double? LoadPercent);

/// <summary>
/// Zero-driver NVIDIA GPU reader using nvml.dll shipped with the NVIDIA driver.
/// CRITICAL OPTIMUS GUARD: Queries Windows PnP CM_POWER_DATA (DEVPKEY_Device_PowerData)
/// via cfgmgr32.dll BEFORE touching NVML. If the NVIDIA PCI device is not in PowerDeviceD0
/// (e.g., sleeping in D3Cold), NVML is NOT called so the dGPU is never woken up (saves ~17W
/// idle heat and prevents unnecessary fan spin-up).
/// </summary>
public sealed class NvmlGpuProvider : IDisposable
{
    private const int NvmlSuccess = 0;
    private const uint NvmlTemperatureGpu = 0;
    private const uint PowerDeviceD0 = 1;

    private const uint CrSuccess = 0;
    private const uint CmLocateDevNodeNormal = 0x00000000;
    private const uint CmGetIdListFilterPresent = 0x00000100;

    private static readonly DevPropKey DevPKeyDevicePowerData = new()
    {
        FmtId = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        PId = 32
    };

    private bool _initialized;
    private nint _deviceHandle;
    private uint _nvidiaDevInst;
    private bool _devInstSearched;

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid FmtId;
        public uint PId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_ListW(string? pszFilter, char[] buffer, uint bufferLen, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceId, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_DevNode_PropertyW(
        uint dnDevInst,
        ref DevPropKey propertyKey,
        out uint propertyType,
        byte[]? propertyBuffer,
        ref uint propertyBufferSize,
        uint ulFlags);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlInit_v2();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlShutdown();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetTemperature(nint device, uint sensorType, out uint temp);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetPowerUsage(nint device, out uint powerMilliwatts);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetUtilizationRates(nint device, out NvmlUtilization utilization);

    public NvmlGpuProvider()
    {
        LocateNvidiaDeviceInstance();
    }

    private void LocateNvidiaDeviceInstance()
    {
        _devInstSearched = true;
        try
        {
            if (CM_Get_Device_ID_List_SizeW(out uint len, null, CmGetIdListFilterPresent) != CrSuccess || len == 0)
            {
                return;
            }

            var buf = new char[len];
            if (CM_Get_Device_ID_ListW(null, buf, len, CmGetIdListFilterPresent) != CrSuccess)
            {
                return;
            }

            var all = new string(buf);
            foreach (string id in all.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (id.StartsWith(@"PCI\VEN_10DE", StringComparison.OrdinalIgnoreCase))
                {
                    if (CM_Locate_DevNodeW(out uint devInst, id, CmLocateDevNodeNormal) == CrSuccess)
                    {
                        _nvidiaDevInst = devInst;
                        return;
                    }
                }
            }
        }
        catch
        {
            _nvidiaDevInst = 0;
        }
    }

    private bool IsNvidiaGpuAwakeInD0()
    {
        if (!_devInstSearched)
        {
            LocateNvidiaDeviceInstance();
        }

        if (_nvidiaDevInst == 0)
        {
            return false; // Cannot verify power state -> do not wake dGPU blindly.
        }

        try
        {
            var key = DevPKeyDevicePowerData;
            uint bufSize = 64;
            var buffer = new byte[bufSize];
            uint res = CM_Get_DevNode_PropertyW(_nvidiaDevInst, ref key, out _, buffer, ref bufSize, 0);
            if (res != CrSuccess || bufSize < 8)
            {
                return false;
            }

            // CM_POWER_DATA: offset 0 = PD_Size (4 bytes), offset 4 = PD_MostRecentPowerState (4 bytes)
            uint mostRecentPowerState = BitConverter.ToUInt32(buffer, 4);
            return mostRecentPowerState == PowerDeviceD0;
        }
        catch
        {
            return false;
        }
    }

    private void TryInitializeNvml()
    {
        try
        {
            if (nvmlInit_v2() == NvmlSuccess &&
                nvmlDeviceGetHandleByIndex_v2(0, out _deviceHandle) == NvmlSuccess)
            {
                _initialized = true;
            }
        }
        catch
        {
            _initialized = false;
        }
    }

    public NvmlGpuReading Read()
    {
        // Never wake a sleeping Optimus dGPU (D3Cold) just to poll its temperature.
        // Release any open NVML session so we never keep a handle alive while asleep.
        if (!IsNvidiaGpuAwakeInD0())
        {
            if (_initialized)
            {
                ShutdownNvml();
            }

            return new NvmlGpuReading(null, null, null);
        }

        if (!_initialized)
        {
            TryInitializeNvml();
            if (!_initialized)
            {
                return new NvmlGpuReading(null, null, null);
            }
        }

        double? tempC = null;
        double? powerW = null;
        double? loadPct = null;

        try
        {
            if (nvmlDeviceGetTemperature(_deviceHandle, NvmlTemperatureGpu, out var temp) == NvmlSuccess)
            {
                tempC = temp;
            }

            if (nvmlDeviceGetPowerUsage(_deviceHandle, out var mw) == NvmlSuccess)
            {
                powerW = mw / 1000.0;
            }

            if (nvmlDeviceGetUtilizationRates(_deviceHandle, out var util) == NvmlSuccess)
            {
                loadPct = util.Gpu;
            }
        }
        catch
        {
            // GPU may be transitioning in/out of D3Cold.
        }

        return new NvmlGpuReading(tempC, powerW, loadPct);
    }

    private void ShutdownNvml()
    {
        if (!_initialized)
        {
            return;
        }

        try
        {
            nvmlShutdown();
        }
        catch
        {
            // Ignore shutdown errors.
        }
        finally
        {
            _deviceHandle = nint.Zero;
            _initialized = false;
        }
    }

    public void Dispose()
    {
        ShutdownNvml();
    }
}
