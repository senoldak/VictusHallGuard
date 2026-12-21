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
}
