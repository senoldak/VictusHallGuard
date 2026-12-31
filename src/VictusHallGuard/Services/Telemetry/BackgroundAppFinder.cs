using System.IO;
using System.Text.RegularExpressions;

namespace VictusHallGuard.Services.Telemetry;

public sealed record ProcessNode(int Pid, int ParentPid, string Path, DateTime StartTimeUtc, long MemoryBytes)
{
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
}

public readonly record struct TcpListenerEntry(int Pid, int Port);

public sealed record BackgroundApp(string Key, string Path, IReadOnlyList<ProcessNode> Roots, long MemoryBytes);

public sealed record LocalServer(ProcessNode Root, string Name, IReadOnlyList<int> Ports, string? Project, string? CommandLine, long MemoryBytes);

public sealed record BackgroundScan(IReadOnlyList<BackgroundApp> Apps, IReadOnlyList<string> LearnedKeys);

/// <summary>
/// Decides which apps kept running after their window closed, and which local servers are still listening.
/// Anything doubtful stays off the list, because the list exists to end what is on it.
/// </summary>
public static partial class BackgroundAppFinder
{
    // One of these can run many unrelated scripts, so a window from one script says nothing about the rest.
    private static readonly HashSet<string> Runtimes = new(StringComparer.OrdinalIgnoreCase)
    {
        "node", "bun", "deno", "workerd", "esbuild", "python", "pythonw", "python3", "py", "dotnet",
        "java", "javaw", "ruby", "php", "php-cgi", "go", "hugo", "pwsh"
    };

    [GeneratedRegex(@"\d+(\.\d+)+")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"([^\\/""]+)[\\/]+node_modules[\\/]", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectPattern();

    /// <summary>Identifies an app by its path without version numbers, so an update does not make it a new app.</summary>
    public static string KeyFor(string path) => VersionPattern().Replace(path.ToLowerInvariant(), "*");

    public static string? ProjectFrom(string? commandLine)
    {
        if (commandLine is null) return null;
        var match = ProjectPattern().Match(commandLine);
        return match.Success && match.Groups[1].Value.ToLowerInvariant() is not ("npm" or "nodejs")
            ? match.Groups[1].Value
            : null;
    }

    public static BackgroundScan Find(
        IReadOnlyList<ProcessNode> nodes,
        IReadOnlySet<int> openWindowPids,
        IReadOnlySet<int> shownWindowPids,
        IReadOnlySet<string> seenKeys,
        int guardPid,
        string windowsDirectory)
    {
        var tree = new ProcessTree(nodes);
        bool CanBeApp(ProcessNode n) =>
            !IsUnder(n.Path, windowsDirectory) && !TopCpuProcessService.IsProtected(n.Name) && !Runtimes.Contains(n.Name);

        var learned = nodes
            .Where(n => shownWindowPids.Contains(n.Pid))
            .Select(tree.AppRoot)
            .Where(CanBeApp)
            .Select(n => KeyFor(n.Path))
            .Where(k => !seenKeys.Contains(k))
            .Distinct()
            .ToList();

        bool IsIdle(ProcessNode root) =>
            !tree.Descendants(root).Any(n =>
                n.Pid == guardPid || openWindowPids.Contains(n.Pid) || TopCpuProcessService.IsProtected(n.Name)) &&
            !tree.Ancestors(root).TakeWhile(n => !IsUnder(n.Path, windowsDirectory)).Any(n => openWindowPids.Contains(n.Pid));

        var apps = nodes
            .Where(n => tree.AppRoot(n) == n && CanBeApp(n) && seenKeys.Contains(KeyFor(n.Path)))
            .GroupBy(n => KeyFor(n.Path))
            .Where(g => g.All(IsIdle))
            .Select(g => new BackgroundApp(
                g.Key,
                g.First().Path,
                g.ToList(),
                g.SelectMany(tree.Descendants).Distinct().Sum(n => n.MemoryBytes)))
            .OrderByDescending(a => a.MemoryBytes)
            .ToList();

        return new BackgroundScan(apps, learned);
    }

    public static IReadOnlyList<LocalServer> FindServers(
        IReadOnlyList<ProcessNode> nodes,
        IReadOnlyList<TcpListenerEntry> listeners,
        int guardPid,
        Func<int, string?> commandLineOf)
    {
        var tree = new ProcessTree(nodes);
        var ports = listeners.ToLookup(l => l.Pid, l => l.Port);
        return nodes
            .Where(n => Runtimes.Contains(n.Name) && ports.Contains(n.Pid))
            .Where(n => tree.Descendants(n).All(d => d.Pid != guardPid))
            .Select(n =>
            {
                string? commandLine = commandLineOf(n.Pid);
                return new LocalServer(
                    n, n.Name, ports[n.Pid].Distinct().Order().ToList(),
                    ProjectFrom(commandLine), commandLine, tree.Descendants(n).Sum(d => d.MemoryBytes));
            })
            .OrderBy(s => s.Ports[0])
            .ThenBy(s => s.Root.Pid)
            .ToList();
    }

    private static bool IsUnder(string path, string directory) =>
        path.StartsWith(directory.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private sealed class ProcessTree
    {
        private readonly Dictionary<int, ProcessNode> _byPid;
        private readonly ILookup<int, ProcessNode> _children;

        public ProcessTree(IReadOnlyList<ProcessNode> nodes)
        {
            _byPid = nodes.ToDictionary(n => n.Pid);
            _children = nodes.Where(n => Parent(n) is not null).ToLookup(n => n.ParentPid);
        }

        /// <summary>Windows reuses PIDs, so a "parent" that started after its child is a different process.</summary>
        private ProcessNode? Parent(ProcessNode n) =>
            _byPid.TryGetValue(n.ParentPid, out var p) && p != n && p.StartTimeUtc <= n.StartTimeUtc ? p : null;

        public IEnumerable<ProcessNode> Ancestors(ProcessNode node)
        {
            var visited = new HashSet<int> { node.Pid };
            for (var p = Parent(node); p is not null && visited.Add(p.Pid); p = Parent(p))
            {
                yield return p;
            }
        }

        public IReadOnlyCollection<ProcessNode> Descendants(ProcessNode root)
        {
            var found = new HashSet<ProcessNode> { root };
            var pending = new Queue<ProcessNode>(found);
            while (pending.TryDequeue(out var node))
            {
                foreach (var child in _children[node.Pid].Where(found.Add))
                {
                    pending.Enqueue(child);
                }
            }
            return found;
        }

        /// <summary>Climbs from a helper to the app it ships with: the parent's folder contains the helper.</summary>
        public ProcessNode AppRoot(ProcessNode node)
        {
            var root = node;
            foreach (var parent in Ancestors(node))
            {
                string? folder = System.IO.Path.GetDirectoryName(parent.Path);
                if (folder is null || folder.Length <= 3 || !IsUnder(root.Path, folder)) break;
                root = parent;
            }
            return root;
        }
    }
}
