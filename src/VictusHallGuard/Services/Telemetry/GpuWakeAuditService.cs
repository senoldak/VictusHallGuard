using System.Diagnostics;
using System.Text.RegularExpressions;

namespace VictusHallGuard.Services.Telemetry;

/// <summary>
/// Zero-wake diagnostic helper that identifies user-mode processes holding
/// VRAM/handles on the NVIDIA dGPU using Windows Performance Counters.
/// Never calls nvml.dll or nvidia-smi, so a sleeping dGPU stays asleep.
/// </summary>
public sealed class GpuWakeAuditService
{
    private static readonly Regex PidRegex = new(@"pid_(\d+)_luid_", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex LuidRegex = new(@"(luid_0x[0-9a-f]+_0x[0-9a-f]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private DateTimeOffset _lastPollUtc = DateTimeOffset.MinValue;
    private IReadOnlyList<string> _cachedHolders = [];

    public IReadOnlyList<string> GetSuspectHoldersThrottled(DateTimeOffset now, bool allowQuery)
    {
        if (!allowQuery)
        {
            return _cachedHolders;
        }

        if ((now - _lastPollUtc).TotalSeconds < 5.0)
        {
            return _cachedHolders;
        }

        _lastPollUtc = now;
        try
        {
            var cat = new PerformanceCounterCategory("GPU Process Memory");
            string[] instances = cat.GetInstanceNames();
            if (instances.Length == 0)
            {
                _cachedHolders = [];
                return _cachedHolders;
            }

            // Pick the quieter adapter LUID (on Optimus laptops the iGPU holds most processes).
            var countByLuid = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (string inst in instances)
            {
                var lm = LuidRegex.Match(inst);
                if (!lm.Success) continue;
                string luid = lm.Groups[1].Value;
                countByLuid[luid] = countByLuid.TryGetValue(luid, out int c) ? c + 1 : 1;
            }

            if (countByLuid.Count < 2)
            {
                _cachedHolders = [];
                return _cachedHolders;
            }

            string dgpuLuid = countByLuid.OrderBy(kv => kv.Value).First().Key;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string inst in instances)
            {
                if (!inst.Contains(dgpuLuid, StringComparison.OrdinalIgnoreCase)) continue;
                var pm = PidRegex.Match(inst);
                if (!pm.Success || !int.TryParse(pm.Groups[1].Value, out int pid) || pid <= 4) continue;

                try
                {
                    using var p = Process.GetProcessById(pid);
                    names.Add(p.ProcessName);
                }
                catch
                {
                    // Process exited or inaccessible.
                }
            }

            _cachedHolders = names.OrderBy(n => n).Take(3).ToList();
        }
        catch
        {
            _cachedHolders = [];
        }

        return _cachedHolders;
    }
}
