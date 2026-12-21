using System.Diagnostics;
using System.IO;

namespace VictusHallGuard.Services.Guard;

/// <summary>
/// Manages Desktop shortcut, Start Menu shortcut (for easy Taskbar pinning),
/// and Windows Scheduled Task auto-start directly from Settings UI.
/// </summary>
public sealed class SystemIntegrationService
{
    private const string ShortcutFileName = "VictusHallGuard.lnk";
    private const string TaskName = "VictusHallGuard";

    public static string ExecutablePath =>
        Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;

    public static string DesktopShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), ShortcutFileName);

    public static string StartMenuShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), ShortcutFileName);

    public bool HasDesktopShortcut() => File.Exists(DesktopShortcutPath);
    public bool HasStartMenuShortcut() => File.Exists(StartMenuShortcutPath);

    public bool IsStartupTaskRegistered()
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/query /tn \"{TaskName}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            proc?.WaitForExit(3000);
            return proc?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public bool SetDesktopShortcut(bool enabled)
    {
        return enabled
            ? CreateShortcut(DesktopShortcutPath, ExecutablePath, "HP Victus 16 Termal & Hall Sensör Koruması")
            : DeleteIfExists(DesktopShortcutPath);
    }

    public bool SetStartMenuShortcut(bool enabled)
    {
        return enabled
            ? CreateShortcut(StartMenuShortcutPath, ExecutablePath, "HP Victus 16 Termal & Hall Sensör Koruması")
            : DeleteIfExists(StartMenuShortcutPath);
    }

    public bool SetStartupTask(bool enabled)
    {
        try
        {
            string exe = ExecutablePath;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            {
                return false;
            }

            string psCommand = enabled
                ? $"$a = New-ScheduledTaskAction -Execute '{EscapePs(exe)}' -Argument '--minimized'; " +
                  "$t = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME; " +
                  "$p = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Highest; " +
                  "$s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Days 0) -MultipleInstances IgnoreNew; " +
                  $"Register-ScheduledTask -TaskName '{TaskName}' -Action $a -Trigger $t -Principal $p -Settings $s -Force | Out-Null"
                : $"if (Get-ScheduledTask -TaskName '{TaskName}' -ErrorAction SilentlyContinue) {{ Unregister-ScheduledTask -TaskName '{TaskName}' -Confirm:$false }}";

            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{psCommand}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            proc?.WaitForExit(6000);
            return proc?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool CreateShortcut(string lnkPath, string targetExe, string description)
    {
        if (string.IsNullOrWhiteSpace(targetExe) || !File.Exists(targetExe))
        {
            return false;
        }

        try
        {
            string workDir = Path.GetDirectoryName(targetExe) ?? string.Empty;
            string script =
                "$ws = New-Object -ComObject WScript.Shell; " +
                $"$sc = $ws.CreateShortcut('{EscapePs(lnkPath)}'); " +
                $"$sc.TargetPath = '{EscapePs(targetExe)}'; " +
                $"$sc.WorkingDirectory = '{EscapePs(workDir)}'; " +
                $"$sc.IconLocation = '{EscapePs(targetExe)},0'; " +
                $"$sc.Description = '{EscapePs(description)}'; " +
                "$sc.Save()";

            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{script}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            proc?.WaitForExit(5000);
            return proc?.ExitCode == 0 && File.Exists(lnkPath);
        }
        catch
        {
            return false;
        }
    }

    private static bool DeleteIfExists(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string EscapePs(string s) => s.Replace("'", "''");
}
