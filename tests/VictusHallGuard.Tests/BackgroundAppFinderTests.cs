using VictusHallGuard.Services.Telemetry;
using Xunit;

namespace VictusHallGuard.Tests;

public sealed class BackgroundAppFinderTests
{
    private const string WhatsApp = @"C:\Program Files\WindowsApps\5319275A.WhatsAppDesktop_2.2649.103.0_x64__cv1g1gvanyjgm\WhatsApp.Root.exe";
    private const string WebView = @"C:\Program Files (x86)\Microsoft\EdgeWebView\Application\159.0.4402.78\msedgewebview2.exe";
    private const string Steam = @"C:\Program Files (x86)\Steam\steam.exe";
    private const string SteamHelper = @"C:\Program Files (x86)\Steam\bin\cef\steamwebhelper.exe";
    private const string Node = @"C:\Program Files\nodejs\node.exe";
    private const int GuardPid = 9999;
    private static readonly DateTime T0 = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);

    private static ProcessNode P(int pid, int parent, string path, int startedAfter = 0, long mb = 10) =>
        new(pid, parent, path, T0.AddSeconds(startedAfter), mb * 1024 * 1024);

    private static BackgroundScan Find(ProcessNode[] nodes, int[] open, string[] seen, int[]? shown = null) =>
        BackgroundAppFinder.Find(nodes, open.ToHashSet(), (shown ?? open).ToHashSet(), seen.ToHashSet(), GuardPid, @"C:\Windows");

    private static string Key(string path) => BackgroundAppFinder.KeyFor(path);

    [Fact]
    public void App_With_Window_Is_Learned_But_Not_Listed()
    {
        var scan = Find([P(10, 1, WhatsApp)], open: [10], seen: []);
        Assert.Empty(scan.Apps);
        Assert.Equal([Key(WhatsApp)], scan.LearnedKeys);
    }

    [Fact]
    public void Seen_App_Without_Window_Is_Listed_With_Memory_Of_Its_Whole_Tree()
    {
        var scan = Find([P(10, 1, WhatsApp, 0, 100), P(11, 10, WebView, 1, 300)], open: [], seen: [Key(WhatsApp)]);
        var app = Assert.Single(scan.Apps);
        Assert.Equal(400L * 1024 * 1024, app.MemoryBytes);
        Assert.Equal(10, Assert.Single(app.Roots).Pid);
    }

    [Fact]
    public void App_That_Never_Had_A_Window_Is_Not_Listed()
    {
        Assert.Empty(Find([P(10, 1, WhatsApp)], open: [], seen: []).Apps);
    }

    [Fact]
    public void Key_Survives_An_App_Update()
    {
        Assert.Equal(Key(WhatsApp), Key(WhatsApp.Replace("2.2649.103.0", "2.2701.5.0")));
        Assert.Equal(Key(@"C:\U\Discord\app-1.0.9\Discord.exe"), Key(@"C:\U\Discord\app-1.1.0\Discord.exe"));
        Assert.NotEqual(Key(WhatsApp), Key(Steam));
    }

    [Fact]
    public void Helper_Window_Counts_For_The_App_That_Owns_It()
    {
        ProcessNode[] nodes = [P(10, 1, Steam), P(11, 10, SteamHelper, 1)];
        Assert.Equal([Key(Steam)], Find(nodes, open: [11], seen: []).LearnedKeys);
        Assert.Empty(Find(nodes, open: [11], seen: [Key(Steam)]).Apps);
        Assert.Equal(10, Assert.Single(Assert.Single(Find(nodes, open: [], seen: [Key(Steam)]).Apps).Roots).Pid);
    }

    [Fact]
    public void App_Is_Not_Listed_While_A_Child_Program_Has_A_Window()
    {
        ProcessNode[] nodes = [P(10, 1, Steam), P(12, 10, @"D:\Games\Foo\foo.exe", 5)];
        Assert.Empty(Find(nodes, open: [12], seen: [Key(Steam)]).Apps);
    }

    [Fact]
    public void Helper_Of_An_App_With_An_Open_Window_Is_Not_Listed()
    {
        const string helper = @"C:\Helpers\helper.exe";
        ProcessNode[] nodes = [P(10, 1, @"C:\Editor\editor.exe"), P(11, 10, helper, 1)];
        Assert.Empty(Find(nodes, open: [10], seen: [Key(helper)]).Apps);
    }

    [Fact]
    public void Window_On_Another_Desktop_Is_Open_But_Not_Learned()
    {
        var scan = Find([P(10, 1, WhatsApp)], open: [10], seen: [Key(WhatsApp)], shown: []);
        Assert.Empty(scan.Apps);
        Assert.Empty(scan.LearnedKeys);
    }

    [Fact]
    public void Second_Instance_With_A_Window_Keeps_The_App_Off_The_List()
    {
        Assert.Empty(Find([P(10, 1, Steam), P(20, 1, Steam)], open: [20], seen: [Key(Steam)]).Apps);
    }

    [Fact]
    public void Reused_Parent_Pid_Does_Not_Adopt_An_Older_Process()
    {
        ProcessNode[] nodes = [P(10, 1, Steam, startedAfter: 100), P(12, 10, @"D:\Games\Foo\foo.exe", startedAfter: 5)];
        Assert.Single(Find(nodes, open: [12], seen: [Key(Steam)]).Apps);
    }

    [Fact]
    public void Parent_Cycle_Does_Not_Hang()
    {
        ProcessNode[] nodes = [P(10, 11, Steam), P(11, 10, Steam)];
        Find(nodes, open: [], seen: [Key(Steam)]);
        BackgroundAppFinder.FindServers(nodes, [new TcpListenerEntry(10, 80)], GuardPid, _ => null);
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\notepad.exe")]
    [InlineData(@"C:\Tools\explorer.exe")]
    [InlineData(Node)]
    public void Windows_Protected_And_Runtime_Processes_Are_Never_Apps(string path)
    {
        var scan = Find([P(10, 1, path)], open: [], seen: [Key(path)], shown: [10]);
        Assert.Empty(scan.Apps);
        Assert.Empty(scan.LearnedKeys);
    }

    [Fact]
    public void App_That_Started_The_Guard_Is_Never_Listed()
    {
        ProcessNode[] nodes = [P(10, 1, Steam), P(GuardPid, 10, @"D:\VictusHallGuard.exe", 1)];
        Assert.Empty(Find(nodes, open: [], seen: [Key(Steam)]).Apps);
    }

    [Fact]
    public void Servers_Are_Listed_Per_Process_With_Ports_And_Project()
    {
        ProcessNode[] nodes = [P(10, 1, Node), P(20, 1, Node), P(30, 1, WhatsApp), P(40, 1, Node)];
        TcpListenerEntry[] listeners = [new(10, 4321), new(10, 24678), new(10, 4321), new(20, 4321), new(30, 5000)];
        var servers = BackgroundAppFinder.FindServers(nodes, listeners, GuardPid,
            pid => pid == 10 ? "\"node\" \"C:\\code\\virdly\\node_modules\\.bin\\\\..\\astro\\bin\\astro.mjs\" preview" : null);

        Assert.Equal([10, 20], servers.Select(s => s.Root.Pid));
        Assert.Equal([4321, 24678], servers[0].Ports);
        Assert.Equal("virdly", servers[0].Project);
        Assert.Equal("node", servers[0].Name);
        Assert.Null(servers[1].Project);
    }

    [Fact]
    public void Server_That_Started_The_Guard_Is_Never_Listed()
    {
        ProcessNode[] nodes = [P(10, 1, Node), P(GuardPid, 10, @"D:\VictusHallGuard.exe", 1)];
        Assert.Empty(BackgroundAppFinder.FindServers(nodes, [new(10, 3000)], GuardPid, _ => null));
    }

    [Theory]
    [InlineData(@"node C:\Users\me\AppData\Roaming\npm\node_modules\serve\main.js", null)]
    [InlineData(@"node D:/code/turkce/node_modules/vite/bin/vite.js", "turkce")]
    [InlineData("python -m http.server", null)]
    [InlineData(null, null)]
    public void Project_Comes_From_The_Folder_Holding_Node_Modules(string? commandLine, string? expected)
    {
        Assert.Equal(expected, BackgroundAppFinder.ProjectFrom(commandLine));
    }
}
