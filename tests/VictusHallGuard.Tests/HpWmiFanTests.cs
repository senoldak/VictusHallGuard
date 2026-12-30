using System.Collections.Concurrent;
using System.Diagnostics;
using VictusHallGuard.Services.Guard;
using VictusHallGuard.Services.Telemetry;

namespace VictusHallGuard.Tests;

public sealed class HpWmiFanTests
{
    private static readonly DateTimeOffset T = new(2026, 12, 23, 1, 0, 0, TimeSpan.Zero);

    private static BiosTransition SyncAndSettle(HpWmiFanController fan, bool want, double seconds)
    {
        var result = fan.Sync(want, T.AddSeconds(seconds));
        Assert.True(SpinWait.SpinUntil(() => !fan.IsBusy, 5000));
        return result;
    }

    [Fact]
    public void Engages_Refreshes_And_Restores()
    {
        var calls = new ConcurrentQueue<bool>();
        using var fan = new HpWmiFanController((on, _) => { calls.Enqueue(on); return true; });

        SyncAndSettle(fan, true, 0);
        Assert.Equal(BiosTransition.Engaged, SyncAndSettle(fan, true, 2));
        SyncAndSettle(fan, true, 60);
        Assert.Equal([true], calls);

        SyncAndSettle(fan, true, 77);
        Assert.Equal([true, true], calls);

        SyncAndSettle(fan, false, 80);
        Assert.Equal(BiosTransition.Restored, SyncAndSettle(fan, false, 82));
        Assert.False(fan.IsMaxFanActive);
        Assert.Equal([true, true, false], calls);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void Startup_Restores_Once_Only_When_Asked(bool restoreFirst, int expectedCalls)
    {
        var calls = new ConcurrentQueue<bool>();
        using var fan = new HpWmiFanController((on, _) => { calls.Enqueue(on); return true; }, restoreFirst);

        for (int s = 0; s <= 6; s += 2) SyncAndSettle(fan, false, s);
        Assert.Equal(expectedCalls, calls.Count);
        Assert.DoesNotContain(true, calls);
    }

    [Fact]
    public void Lost_KeepAlive_Reports_Fault_Then_Recovers()
    {
        bool accept = true;
        using var fan = new HpWmiFanController((_, _) => accept);
        SyncAndSettle(fan, true, 0);
        SyncAndSettle(fan, true, 2);
        Assert.True(fan.IsMaxFanActive);

        accept = false;
        var seen = new List<BiosTransition>();
        for (int s = 77; s <= 83; s += 2) seen.Add(SyncAndSettle(fan, true, s));
        Assert.Single(seen, BiosTransition.Faulted);
        Assert.False(fan.IsMaxFanActive);

        accept = true;
        SyncAndSettle(fan, true, 150);
        Assert.Equal(BiosTransition.Engaged, SyncAndSettle(fan, true, 152));
    }

    [Fact]
    public void Failed_Restore_Is_Not_Reported_As_Success_And_Is_Retried()
    {
        bool acceptRestore = false;
        using var fan = new HpWmiFanController((on, _) => on || acceptRestore);
        SyncAndSettle(fan, true, 0);
        SyncAndSettle(fan, true, 2);

        SyncAndSettle(fan, false, 4);
        Assert.Equal(BiosTransition.None, SyncAndSettle(fan, false, 6));
        Assert.True(fan.IsMaxFanActive);

        acceptRestore = true;
        SyncAndSettle(fan, false, 8);
        Assert.Equal(BiosTransition.Restored, SyncAndSettle(fan, false, 10));
    }

    [Fact]
    public void Stuck_Bios_Call_Never_Blocks_Caller_And_Writes_Stay_Ordered()
    {
        using var release = new ManualResetEventSlim();
        var calls = new ConcurrentQueue<bool>();
        using var fan = new HpWmiFanController((on, _) => { release.Wait(); calls.Enqueue(on); return true; });

        var clock = Stopwatch.StartNew();
        fan.Sync(true, T);
        Assert.Equal(BiosTransition.Faulted, fan.Sync(true, T.AddSeconds(31)));
        Assert.Equal(BiosTransition.None, fan.Sync(true, T.AddSeconds(33)));
        Assert.False(fan.RestoreAutoFan(TimeSpan.FromMilliseconds(50)));
        Assert.True(clock.ElapsedMilliseconds < 2000);

        release.Set();
        Assert.True(SpinWait.SpinUntil(() => !fan.IsBusy, 5000));
        Assert.Equal([true, false], calls);
        fan.Sync(false, T.AddSeconds(35));
        Assert.False(fan.IsMaxFanActive);
    }

    [Theory]
    [InlineData(true, "10:0,0 27:1,0 2D:0,0")]
    [InlineData(false, "10:0,0 27:0,0 2E:0,0")]
    public void Sends_Expected_Bios_Commands_And_Requires_Every_Step(bool engage, string expected)
    {
        var sent = new List<string>();
        uint rejected = 0;
        byte[]? Invoke(uint cmd, byte[] p)
        {
            sent.Add($"{cmd:X}:{p[0]},{p[1]}");
            return cmd == rejected ? null : [58, 61];
        }

        Assert.True(HpWmiFanController.SendFanCommands(engage, Invoke, CancellationToken.None, 3, 1));
        Assert.Equal(expected, string.Join(' ', sent));

        foreach (uint cmd in new uint[] { 0x10, 0x27, engage ? 0x2Du : 0x2Eu })
        {
            rejected = cmd;
            Assert.False(HpWmiFanController.SendFanCommands(engage, Invoke, CancellationToken.None, 3, 1));
        }
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(58, 0, false)]
    [InlineData(22, 22, false)]
    [InlineData(44, 41, true)]
    public void Engage_Is_Confirmed_Only_When_Both_Fans_Spin_Up(int cpu, int gpu, bool confirmed)
    {
        byte[]? Invoke(uint cmd, byte[] p) => cmd == 0x2D ? [(byte)cpu, (byte)gpu] : [0, 0];
        Assert.Equal(confirmed, HpWmiFanController.SendFanCommands(true, Invoke, CancellationToken.None, 3, 1));
    }

    [Fact]
    public void Restore_Interrupts_Spin_Up_Wait_And_Runs_After_Unconfirmed_Engage()
    {
        var sent = new ConcurrentQueue<uint>();
        using var engaging = new ManualResetEventSlim();
        using var fan = new HpWmiFanController((on, superseded) => HpWmiFanController.SendFanCommands(on, (cmd, _) =>
        {
            sent.Enqueue(cmd);
            if (cmd == 0x2D) engaging.Set();
            return [0, 0];
        }, superseded));

        fan.Sync(true, T);
        Assert.True(engaging.Wait(5000));
        Assert.False(fan.IsMaxFanActive);
        Assert.True(fan.RestoreAutoFan(TimeSpan.FromSeconds(2)));
        Assert.Equal(0x2Eu, sent.Last());
    }

    [Fact]
    public void Reader_Drops_Stale_Rpm_And_Recovers()
    {
        byte[]? response = [22, 24];
        var reader = new HpWmiFanReader(() => response);
        FanRpmReading Read(double s)
        {
            var r = reader.ReadThrottled(T.AddSeconds(s), allowQuery: true);
            Assert.True(SpinWait.SpinUntil(() => !reader.IsBusy, 5000));
            return r;
        }

        Read(0);
        Assert.Equal(new FanRpmReading(2200, 2400), Read(2));

        response = null;
        for (int s = 4; s <= 24; s += 4) Read(s);
        Assert.Equal(new FanRpmReading(null, null), Read(26));

        response = [50, 53];
        Read(100);
        Assert.Equal(new FanRpmReading(5000, 5300), Read(102));
    }
}
