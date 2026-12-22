using System.Diagnostics;

namespace VictusHallGuard.Services.Telemetry;

public sealed record TopCpuProcessInfo(int Pid, string Name, double CpuPercent);

public sealed record GroupedCpuProcessInfo(string Name, int Count, int? SinglePid, double TotalCpuPercent);

/// <summary>
/// Lightweight delta-based CPU consumer sampler with strict Windows system-process protection.
/// Never kills protected OS or guard processes and validates PID+Name before termination.
/// </summary>
public sealed class TopCpuProcessService
{
    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System",
        "Idle",
        "Registry",
        "Memory Compression",
        "smss",
        "csrss",
        "wininit",
        "services",
        "lsass",
        "winlogon",
        "fontdrvhost",
        "dwm",
        "svchost",
        "explorer",
        "sihost",
        "taskhostw",
        "ctfmon",
        "RuntimeBroker",
        "SearchHost",
        "StartMenuExperienceHost",
        "ShellExperienceHost",
        "TextInputHost",
        "MsMpEng",
        "NisSrv",
        "SecurityHealthService",
        "audiodg",
        "spoolsv",
        "VictusHallGuard",
        "HPOmenCap",
        "OmenCap",
        "PawnIO"
    };

    private readonly Dictionary<int, (TimeSpan TotalCpu, DateTimeOffset SampledAt)> _prev = new();

    public static bool IsProtected(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return true;
        return ProtectedProcessNames.Contains(processName.Trim());
    }

    public IReadOnlyList<TopCpuProcessInfo> SampleTop(int maxCount = 3, double minCpuPercent = 1.0)
    {
        var now = DateTimeOffset.UtcNow;
        int cores = Math.Max(1, Environment.ProcessorCount);
        var currentPids = new HashSet<int>();
        var results = new List<TopCpuProcessInfo>();

        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            return results;
        }

        foreach (var proc in processes)
        {
            try
            {
                int pid = proc.Id;
                if (pid <= 4) continue;
                currentPids.Add(pid);

                string name = proc.ProcessName;
                if (IsProtected(name)) continue;

                TimeSpan totalCpu = proc.TotalProcessorTime;
                if (_prev.TryGetValue(pid, out var prev))
                {
                    double elapsedMs = (now - prev.SampledAt).TotalMilliseconds;
                    if (elapsedMs > 200)
                    {
                        double cpuDeltaMs = (totalCpu - prev.TotalCpu).TotalMilliseconds;
                        double pct = Math.Clamp((cpuDeltaMs / (elapsedMs * cores)) * 100.0, 0.0, 100.0);
                        if (pct >= minCpuPercent)
                        {
                            results.Add(new TopCpuProcessInfo(pid, name, pct));
                        }
                    }
                }

                _prev[pid] = (totalCpu, now);
            }
            catch
            {
                // Access denied or process exited during sampling; skip safely.
            }
            finally
            {
                proc.Dispose();
            }
        }

        // Prune exited PIDs so dictionary never grows unbounded.
        foreach (int oldPid in _prev.Keys.Where(k => !currentPids.Contains(k)).ToList())
        {
            _prev.Remove(oldPid);
        }

        return results
            .OrderByDescending(r => r.CpuPercent)
            .Take(Math.Max(1, maxCount))
            .ToList();
    }

    public IReadOnlyList<GroupedCpuProcessInfo> SampleTopGrouped(int maxCount = 3, double minCpuPercent = 1.0)
    {
        var raw = SampleTop(maxCount: 64, minCpuPercent: 0.5);
        return GroupByName(raw, maxCount, minCpuPercent);
    }

    public static IReadOnlyList<GroupedCpuProcessInfo> GroupByName(
        IEnumerable<TopCpuProcessInfo> items,
        int maxCount = 3,
        double minCpuPercent = 1.0)
    {
        return items
            .GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var list = g.ToList();
                return new GroupedCpuProcessInfo(
                    Name: list[0].Name,
                    Count: list.Count,
                    SinglePid: list.Count == 1 ? list[0].Pid : null,
                    TotalCpuPercent: list.Sum(x => x.CpuPercent));
            })
            .Where(g => g.TotalCpuPercent >= minCpuPercent)
            .OrderByDescending(g => g.TotalCpuPercent)
            .Take(Math.Max(1, maxCount))
            .ToList();
    }

    public bool TryTerminateProcess(int pid, string expectedName, out string reason)
    {
        if (pid <= 4 || IsProtected(expectedName))
        {
            reason = "Sistem veya korumalı süreç kapatılamaz.";
            return false;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!string.Equals(proc.ProcessName, expectedName, StringComparison.OrdinalIgnoreCase) || IsProtected(proc.ProcessName))
            {
                reason = "Süreç değişmiş veya korumalı; işlem iptal edildi.";
                return false;
            }

            if (proc.CloseMainWindow())
            {
                if (proc.WaitForExit(1500))
                {
                    reason = $"{expectedName} (PID {pid}) kapatıldı.";
                    return true;
                }
            }

            proc.Kill(entireProcessTree: false);
            reason = $"{expectedName} (PID {pid}) sonlandırıldı.";
            return true;
        }
        catch (ArgumentException)
        {
            reason = $"{expectedName} zaten kapanmış.";
            return true;
        }
        catch (Exception ex)
        {
            reason = $"{expectedName} kapatılamadı: {ex.Message}";
            return false;
        }
    }
}
