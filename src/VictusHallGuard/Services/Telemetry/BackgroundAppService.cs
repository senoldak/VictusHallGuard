using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace VictusHallGuard.Services.Telemetry;

/// <summary>One closable row. <see cref="AppKey"/> is null for a local server.</summary>
public sealed record BackgroundItem(
    string Id, string Title, string? Detail, string ToolTip, long MemoryBytes, string? AppKey, IReadOnlyList<ProcessNode> Roots);

public sealed record BackgroundItems(IReadOnlyList<BackgroundItem> Items, IReadOnlyList<string> LearnedKeys);

/// <summary>
/// Reads processes, windows and listening ports from Windows, and ends what the user picks.
/// Calls must not overlap, except <see cref="Close"/>, which keeps no state.
/// </summary>
public sealed class BackgroundAppService
{
    private static readonly TimeSpan WindowlessGrace = TimeSpan.FromSeconds(10);
    private static readonly string WindowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    private readonly Dictionary<string, DateTimeOffset> _windowlessSince = new();

    public BackgroundItems Scan(IReadOnlySet<string> seenKeys, DateTimeOffset now)
    {
        var (apps, servers, learned) = Capture(seenKeys);

        // An app has no window while it starts or switches windows, so wait before calling it closed.
        foreach (string key in _windowlessSince.Keys.Except(apps.Select(a => a.Key)).ToList())
        {
            _windowlessSince.Remove(key);
        }
        foreach (var app in apps)
        {
            _windowlessSince.TryAdd(app.Key, now);
        }

        var items = apps
            .Where(a => now - _windowlessSince[a.Key] >= WindowlessGrace)
            .Select(a => new BackgroundItem(a.Key, DisplayName(a.Path), null, a.Path, a.MemoryBytes, a.Key, a.Roots))
            .Concat(servers.Select(s => new BackgroundItem(
                $"server:{s.Root.Pid}",
                $"{s.Name} :{string.Join(", ", s.Ports)}",
                s.Project,
                s.CommandLine ?? s.Root.Path,
                s.MemoryBytes,
                null,
                [s.Root])))
            .ToList();
        return new BackgroundItems(items, learned);
    }

    /// <summary>Ends the item only if a fresh scan still finds the same processes in the background.</summary>
    public static bool Close(BackgroundItem item, out string message)
    {
        try
        {
            var (apps, servers, _) = Capture(item.AppKey is null ? new HashSet<string>() : new HashSet<string> { item.AppKey });
            var current = item.AppKey is null
                ? servers.Select(s => s.Root)
                : apps.SelectMany(a => a.Roots);
            var roots = current.Where(c => item.Roots.Any(r => r.Pid == c.Pid && r.StartTimeUtc == c.StartTimeUtc)).ToList();
            if (roots.Count == 0)
            {
                message = $"{item.Title} kapanmış veya yeniden açılmış; işlem yapılmadı.";
                return false;
            }

            foreach (var root in roots)
            {
                using var process = Process.GetProcessById(root.Pid);
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }

            message = $"{item.Title} kapatıldı.";
            return true;
        }
        catch (ArgumentException)
        {
            message = $"{item.Title} zaten kapanmış.";
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or AggregateException)
        {
            message = $"{item.Title} kapatılamadı: {ex.Message}";
            return false;
        }
    }

    private static (IReadOnlyList<BackgroundApp> Apps, IReadOnlyList<LocalServer> Servers, IReadOnlyList<string> Learned) Capture(
        IReadOnlySet<string> seenKeys)
    {
        // Windows are read last: one that opens during the scan then still protects its app.
        var nodes = ReadProcesses();
        var listeners = ReadListeners();
        var (open, shown) = ReadWindows();
        var scan = BackgroundAppFinder.Find(nodes, open, shown, seenKeys, Environment.ProcessId, WindowsDirectory);
        var servers = BackgroundAppFinder.FindServers(nodes, listeners, Environment.ProcessId, ReadCommandLine);
        return (scan.Apps, servers, scan.LearnedKeys);
    }

    private static string DisplayName(string path)
    {
        string fileName = System.IO.Path.GetFileNameWithoutExtension(path);
        try
        {
            string? description = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
            string name = string.IsNullOrEmpty(description) ? fileName : description;
            return name.EndsWith(".Root", StringComparison.OrdinalIgnoreCase) ? name[..^5] : name;
        }
        catch (System.IO.FileNotFoundException)
        {
            return fileName; // The app was updated or removed while it was still running.
        }
    }

    private static List<ProcessNode> ReadProcesses()
    {
        var nodes = new List<ProcessNode>();
        ProcessIdToSessionId(Environment.ProcessId, out int ownSession);
        nint snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == -1) return nodes;
        try
        {
            var entry = new ProcessEntry { Size = Marshal.SizeOf<ProcessEntry>() };
            for (bool more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry))
            {
                if (ProcessIdToSessionId(entry.Pid, out int session) && session == ownSession &&
                    ReadProcess(entry.Pid, entry.ParentPid) is { } node)
                {
                    nodes.Add(node);
                }
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return nodes;
    }

    private static ProcessNode? ReadProcess(int pid, int parentPid)
    {
        nint handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == 0) return null;
        try
        {
            var path = new char[1024];
            int length = path.Length;
            var memory = new ProcessMemoryCounters { Size = Marshal.SizeOf<ProcessMemoryCounters>() };
            return QueryFullProcessImageName(handle, 0, path, ref length) &&
                   GetProcessTimes(handle, out long created, out _, out _, out _) &&
                   GetProcessMemoryInfo(handle, ref memory, memory.Size)
                ? new ProcessNode(pid, parentPid, new string(path, 0, length), DateTime.FromFileTimeUtc(created), (long)memory.WorkingSetSize)
                : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static string? ReadCommandLine(int pid)
    {
        nint handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == 0) return null;
        nint buffer = 0;
        try
        {
            NtQueryInformationProcess(handle, ProcessCommandLineInformation, 0, 0, out int size);
            if (size <= 0) return null;
            buffer = Marshal.AllocHGlobal(size);
            if (NtQueryInformationProcess(handle, ProcessCommandLineInformation, buffer, size, out _) != 0) return null;
            var text = Marshal.PtrToStructure<UnicodeString>(buffer);
            return text.Buffer == 0 ? null : Marshal.PtrToStringUni(text.Buffer, text.Length / 2);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            CloseHandle(handle);
        }
    }

    private static (HashSet<int> Open, HashSet<int> Shown) ReadWindows()
    {
        var open = new HashSet<int>();
        var shown = new HashSet<int>();
        EnumWindows((window, _) =>
        {
            nint owner = GetWindow(window, GwOwner);
            if (!IsWindowVisible(window) || GetWindowTextLength(window) == 0 ||
                (owner != 0 && IsWindowVisible(owner)) ||
                (GetWindowLong(window, GwlExStyle) & WsExToolWindow) != 0)
            {
                return true;
            }

            // Windows itself hides ("cloaks") windows on other virtual desktops; those are still open.
            int cloaked = DwmGetWindowAttribute(window, DwmwaCloaked, out int value, sizeof(int)) == 0 ? value : 0;
            if ((cloaked & DwmCloakedApp) != 0) return true;

            GetWindowThreadProcessId(window, out int pid);
            open.Add(pid);
            if (cloaked == 0) shown.Add(pid);
            return true;
        }, 0);
        return (open, shown);
    }

    private static List<TcpListenerEntry> ReadListeners()
    {
        var listeners = new List<TcpListenerEntry>();
        ReadListeners(listeners, AfInet, rowSize: 24, portOffset: 8, pidOffset: 20);
        ReadListeners(listeners, AfInet6, rowSize: 56, portOffset: 20, pidOffset: 52);
        return listeners;
    }

    private static void ReadListeners(List<TcpListenerEntry> listeners, int family, int rowSize, int portOffset, int pidOffset)
    {
        int size = 0;
        GetExtendedTcpTable(0, ref size, false, family, TcpTableOwnerPidListener, 0);
        size += 4096; // Room for ports opened between the two calls.
        nint table = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(table, ref size, false, family, TcpTableOwnerPidListener, 0) != 0) return;
            int count = Marshal.ReadInt32(table);
            for (int i = 0; i < count; i++)
            {
                nint row = table + 4 + i * rowSize;
                int port = (ushort)IPAddress.NetworkToHostOrder(Marshal.ReadInt16(row, portOffset));
                listeners.Add(new TcpListenerEntry(Marshal.ReadInt32(row, pidOffset), port));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(table);
        }
    }

    private const uint Th32csSnapProcess = 0x2;
    private const int ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessCommandLineInformation = 60;
    private const uint GwOwner = 4;
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x80;
    private const int DwmwaCloaked = 14;
    private const int DwmCloakedApp = 1;
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidListener = 3;

    private delegate bool EnumWindowsProc(nint window, nint parameter);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public int Size;
        public int Usage;
        public int Pid;
        public nint DefaultHeapId;
        public int ModuleId;
        public int Threads;
        public int ParentPid;
        public int BasePriority;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public int Size;
        public int PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint flags, int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
    private static extern bool Process32First(nint snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
    private static extern bool Process32Next(nint snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll")]
    private static extern nint OpenProcess(int access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(int pid, out int sessionId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    private static extern bool QueryFullProcessImageName(nint process, int flags, [Out] char[] path, ref int length);

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(nint process, out long created, out long exited, out long kernel, out long user);

    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
    private static extern bool GetProcessMemoryInfo(nint process, ref ProcessMemoryCounters counters, int size);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int infoClass, nint buffer, int size, out int needed);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextLengthW")]
    private static extern int GetWindowTextLength(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint relation);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint window, int index);

    [DllImport("user32.dll")]
    private static extern int GetWindowThreadProcessId(nint window, out int pid);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);

    [DllImport("iphlpapi.dll")]
    private static extern int GetExtendedTcpTable(nint table, ref int size, bool sorted, int family, int tableClass, int reserved);
}
