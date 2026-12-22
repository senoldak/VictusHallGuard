using VictusHallGuard.Services.Telemetry;
using Xunit;

namespace VictusHallGuard.Tests;

public sealed class TopCpuProcessServiceTests
{
    [Theory]
    [InlineData("System")]
    [InlineData("dwm")]
    [InlineData("svchost")]
    [InlineData("explorer")]
    [InlineData("lsass")]
    [InlineData("VictusHallGuard")]
    [InlineData("HPOmenCap")]
    [InlineData("")]
    public void ProtectedSystemProcesses_AreAlwaysBlocked(string name)
    {
        Assert.True(TopCpuProcessService.IsProtected(name));

        var svc = new TopCpuProcessService();
        bool ok = svc.TryTerminateProcess(999999, name, out string reason);
        Assert.False(ok);
        Assert.Contains("korumalı", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("chrome")]
    [InlineData("ffmpeg")]
    [InlineData("notepad")]
    public void RegularUserApps_AreNotProtected(string name)
    {
        Assert.False(TopCpuProcessService.IsProtected(name));
    }

    [Fact]
    public void LowSystemPids_AreAlwaysBlocked()
    {
        var svc = new TopCpuProcessService();
        Assert.False(svc.TryTerminateProcess(0, "chrome", out _));
        Assert.False(svc.TryTerminateProcess(4, "chrome", out _));
    }

    [Fact]
    public void GroupByName_Aggregates_Same_Process_And_Hides_SinglePid_For_Groups()
    {
        var items = new[]
        {
            new TopCpuProcessInfo(101, "node", 4.0),
            new TopCpuProcessInfo(102, "node", 6.5),
            new TopCpuProcessInfo(201, "chrome", 5.0),
            new TopCpuProcessInfo(301, "tiny", 0.4)
        };

        var grouped = TopCpuProcessService.GroupByName(items, maxCount: 3, minCpuPercent: 1.0);

        Assert.Equal(2, grouped.Count);
        Assert.Equal("node", grouped[0].Name);
        Assert.Equal(2, grouped[0].Count);
        Assert.Null(grouped[0].SinglePid);
        Assert.Equal(10.5, grouped[0].TotalCpuPercent, 1);

        Assert.Equal("chrome", grouped[1].Name);
        Assert.Equal(1, grouped[1].Count);
        Assert.Equal(201, grouped[1].SinglePid);
        Assert.Equal(5.0, grouped[1].TotalCpuPercent, 1);
    }
}
