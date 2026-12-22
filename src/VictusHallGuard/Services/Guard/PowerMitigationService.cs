using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using VictusHallGuard.Models;

namespace VictusHallGuard.Services.Guard;

public sealed record PowerJournalEntry(
    string SchemeGuid,
    int OriginalAcMaxProcPercent,
    int OriginalDcMaxProcPercent,
    DateTimeOffset CapturedAtUtc,
    int? OriginalAcBoostMode = null,
    int? OriginalDcBoostMode = null
);

public interface IPowerCommandRunner
{
    (int ExitCode, string StdOut) RunPowerCfg(string arguments);
}

public sealed class ProcessPowerCommandRunner : IPowerCommandRunner
{
    public (int ExitCode, string StdOut) RunPowerCfg(string arguments)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "powercfg.exe",
                    Arguments = arguments,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            proc.Start();
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(5000);
            return (proc.ExitCode, output);
        }
        catch
        {
            return (-1, string.Empty);
        }
    }
}

/// <summary>
/// Crash-safe Windows power mitigation service.
/// Before capping CPU boost (PROCTHROTTLEMAX), writes original scheme values atomically
/// to power_journal.json. Automatically restores on clean exit OR on next startup after crash.
/// Never touches HP EC registers.
/// </summary>
public sealed class PowerMitigationService : IDisposable
{
    private const string SubProcessorGuid = "54533251-82be-4824-96c1-47b60b740d00";
    private const string ProcThrottleMaxGuid = "bc5038f7-23e0-4960-96da-33abaf5935ec";
    private const string PerfBoostModeGuid = "be337238-0d82-4146-a960-4f3749d470c7";

    private static readonly Regex GuidRegex = new(
        @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        RegexOptions.Compiled);

    private static readonly Regex HexValueRegex = new(
        @"0x([0-9a-fA-F]+)",
        RegexOptions.Compiled);

    private readonly IPowerCommandRunner _runner;
    private readonly string _journalPath;
    private PowerJournalEntry? _activeJournal;

    public bool IsBoostCapped => _activeJournal is not null;

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint hWnd, uint msg, nint wParam, nint lParam);

    private const uint WmSysCommand = 0x0112;
    private const nint ScMonitorPower = 0xF170;
    private const nint HwndBroadcast = 0xFFFF;

    public PowerMitigationService(IPowerCommandRunner? runner = null, string? journalPath = null)
    {
        _runner = runner ?? new ProcessPowerCommandRunner();
        _journalPath = journalPath ?? Path.Combine(AppConfig.ConfigDirectory, "power_journal.json");
    }

    /// <summary>
    /// Restores original Windows power settings if a previous run crashed while boost was capped.
    /// </summary>
    public bool RecoverUnfinishedJournalIfPresent()
    {
        if (!File.Exists(_journalPath))
        {
            return false;
        }

        try
        {
            var json = File.ReadAllText(_journalPath);
            var entry = JsonSerializer.Deserialize<PowerJournalEntry>(json);
            if (entry is not null)
            {
                RestoreFromEntry(entry);
            }

            File.Delete(_journalPath);
            _activeJournal = null;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool ApplyBoostCap(int maxProcessorPercent, bool disablePerfBoost = false)
    {
        if (_activeJournal is not null)
        {
            return true;
        }

        maxProcessorPercent = Math.Clamp(maxProcessorPercent, 70, 99);
        var schemeGuid = GetActiveSchemeGuid();
        if (string.IsNullOrWhiteSpace(schemeGuid))
        {
            return false;
        }

        var (acOrig, dcOrig) = QueryCurrentSettingPair(schemeGuid, ProcThrottleMaxGuid, 5, 100, 100);
        int? acBoostOrig = null;
        int? dcBoostOrig = null;
        if (disablePerfBoost)
        {
            (acBoostOrig, dcBoostOrig) = QueryCurrentSettingPair(schemeGuid, PerfBoostModeGuid, 0, 6, 2);
        }

        var entry = new PowerJournalEntry(schemeGuid, acOrig, dcOrig, DateTimeOffset.UtcNow, acBoostOrig, dcBoostOrig);

        // Write crash-recovery journal BEFORE mutating Windows power plan.
        WriteJournalAtomic(entry);
        _activeJournal = entry;

        _runner.RunPowerCfg($"/setacvalueindex {schemeGuid} {SubProcessorGuid} {ProcThrottleMaxGuid} {maxProcessorPercent}");
        _runner.RunPowerCfg($"/setdcvalueindex {schemeGuid} {SubProcessorGuid} {ProcThrottleMaxGuid} {maxProcessorPercent}");
        if (disablePerfBoost)
        {
            _runner.RunPowerCfg($"/setacvalueindex {schemeGuid} {SubProcessorGuid} {PerfBoostModeGuid} 0");
            _runner.RunPowerCfg($"/setdcvalueindex {schemeGuid} {SubProcessorGuid} {PerfBoostModeGuid} 0");
        }

        _runner.RunPowerCfg($"/setactive {schemeGuid}");
        return true;
    }

    public bool RestoreOriginalPowerSettings()
    {
        if (_activeJournal is null)
        {
            return RecoverUnfinishedJournalIfPresent();
        }

        RestoreFromEntry(_activeJournal);
        _activeJournal = null;

        try
        {
            if (File.Exists(_journalPath))
            {
                File.Delete(_journalPath);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }

        return true;
    }

    public bool TriggerHibernateS4()
    {
        // Restore power plan before hibernating so wake-up starts clean.
        RestoreOriginalPowerSettings();
        return SetSuspendState(hibernate: true, forceCritical: false, disableWakeEvent: false);
    }

    public bool TriggerModernStandbyS0ix()
    {
        return SetSuspendState(hibernate: false, forceCritical: false, disableWakeEvent: false);
    }

    public void TurnOffMonitor()
    {
        SendMessage(HwndBroadcast, WmSysCommand, ScMonitorPower, (nint)2);
    }

    private void RestoreFromEntry(PowerJournalEntry entry)
    {
        _runner.RunPowerCfg($"/setacvalueindex {entry.SchemeGuid} {SubProcessorGuid} {ProcThrottleMaxGuid} {entry.OriginalAcMaxProcPercent}");
        _runner.RunPowerCfg($"/setdcvalueindex {entry.SchemeGuid} {SubProcessorGuid} {ProcThrottleMaxGuid} {entry.OriginalDcMaxProcPercent}");
        if (entry.OriginalAcBoostMode.HasValue)
        {
            _runner.RunPowerCfg($"/setacvalueindex {entry.SchemeGuid} {SubProcessorGuid} {PerfBoostModeGuid} {entry.OriginalAcBoostMode.Value}");
        }
        if (entry.OriginalDcBoostMode.HasValue)
        {
            _runner.RunPowerCfg($"/setdcvalueindex {entry.SchemeGuid} {SubProcessorGuid} {PerfBoostModeGuid} {entry.OriginalDcBoostMode.Value}");
        }
        _runner.RunPowerCfg($"/setactive {entry.SchemeGuid}");
    }

    private string? GetActiveSchemeGuid()
    {
        var (exit, output) = _runner.RunPowerCfg("/getactivescheme");
        if (exit != 0 || string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        var match = GuidRegex.Match(output);
        return match.Success ? match.Value : null;
    }

    private (int AcValue, int DcValue) QueryCurrentSettingPair(string schemeGuid, string settingGuid, int minVal, int maxVal, int defaultVal)
    {
        var (exit, output) = _runner.RunPowerCfg($"/q {schemeGuid} {SubProcessorGuid} {settingGuid}");
        if (exit != 0 || string.IsNullOrWhiteSpace(output))
        {
            return (defaultVal, defaultVal);
        }

        var hexValues = new List<int>();
        foreach (string line in output.Split('\n'))
        {
            if (!line.Contains("0x", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var match = HexValueRegex.Match(line);
            if (match.Success &&
                int.TryParse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int val) &&
                val >= minVal && val <= maxVal)
            {
                hexValues.Add(val);
            }
        }

        // Last two 0x values in powercfg /q output are always Current AC and Current DC indexes (locale-independent).
        if (hexValues.Count >= 2)
        {
            return (hexValues[^2], hexValues[^1]);
        }

        return (defaultVal, defaultVal);
    }

    private void WriteJournalAtomic(PowerJournalEntry entry)
    {
        var dir = Path.GetDirectoryName(_journalPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(entry, new JsonSerializerOptions { WriteIndented = true });
        var tmp = _journalPath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, _journalPath, overwrite: true);
    }

    public void Dispose()
    {
        RestoreOriginalPowerSettings();
    }
}
