using System.Collections.Concurrent;
using VictusHallGuard.Models;
using VictusHallGuard.Services.Guard;

namespace VictusHallGuard.Tests;

public sealed class HpChargeLimiterTests
{
    private static readonly DateTimeOffset T = new(2026, 12, 30, 23, 0, 0, TimeSpan.Zero);

    /// <summary>Behaves like the measured 8BD4 firmware: the readback low byte is 05 while inhibited.</summary>
    private sealed class FakeFirmware
    {
        public byte Mode;
        public bool Reject;
        public bool IgnoreWrites;
        public readonly ConcurrentQueue<byte> Writes = new();

        public byte[]? Invoke(uint command, byte[] payload)
        {
            if (Reject) return null;
            if (command == 2)
            {
                Writes.Enqueue(payload[1]);
                if (!IgnoreWrites) Mode = payload[1];
            }
            return [Mode, 0xFF, 0x01, 0x04];
        }
    }

    private static HpChargeLimiter Create(FakeFirmware fw, bool restoreFirst = false) =>
        new((inhibit, _) => HpChargeLimiter.SendChargeCommand(inhibit, fw.Invoke), restoreFirst);

    private static BiosTransition Settle(HpChargeLimiter limiter, bool enabled, int? percent, double seconds)
    {
        var result = limiter.Sync(enabled, percent, T.AddSeconds(seconds));
        Assert.True(SpinWait.SpinUntil(() => !limiter.IsBusy, 5000));
        return result;
    }

    [Fact]
    public void Is_Off_By_Default_And_Then_Never_Writes()
    {
        Assert.False(new AppConfig().EnableChargeLimit);
        var fw = new FakeFirmware();
        using var limiter = Create(fw);
        for (int s = 0; s < 300; s += 2) Settle(limiter, false, 100, s);
        Assert.Empty(fw.Writes);
    }

    [Fact]
    public void Stops_At_80_And_Resumes_At_75()
    {
        var fw = new FakeFirmware();
        using var limiter = Create(fw);

        int s = 0;
        void Step(int percent, byte expectedMode)
        {
            Settle(limiter, true, percent, s += 2);
            Settle(limiter, true, percent, s += 2);
            Assert.Equal(expectedMode, fw.Mode);
        }

        Step(76, 0);
        Step(79, 0);
        Step(80, 5);
        Assert.True(limiter.IsActive);
        Step(79, 5);
        Step(76, 5);
        Step(75, 0);
        Assert.False(limiter.IsActive);
        Step(79, 0);
    }

    [Fact]
    public void Random_Battery_Levels_Never_Break_The_Limits_Or_Flap()
    {
        var random = new Random(8);
        var fw = new FakeFirmware();
        using var limiter = Create(fw);
        int percent = 50, s = 0, crossings = 0;
        bool blocked = false;
        for (int i = 0; i < 3000; i++)
        {
            percent = Math.Clamp(percent + random.Next(-2, 3), 0, 100);
            bool next = percent >= 80 || (percent > 75 && blocked);
            if (next != blocked) crossings++;
            blocked = next;

            Settle(limiter, true, percent, s += 2);
            Settle(limiter, true, percent, s += 2);
            Assert.Equal(blocked ? 5 : 0, fw.Mode);
        }
        Assert.Equal(crossings, fw.Writes.Count);
    }

    [Fact]
    public void Unknown_Battery_Level_Keeps_The_Current_Mode()
    {
        var fw = new FakeFirmware();
        using var limiter = Create(fw);
        Settle(limiter, true, 85, 0);
        Settle(limiter, true, null, 2);
        Settle(limiter, true, null, 4);
        Assert.Equal(5, fw.Mode);
    }

    [Fact]
    public void Full_Charge_Request_Lasts_Until_100_Then_Limits_Again()
    {
        var fw = new FakeFirmware();
        using var limiter = Create(fw);
        Settle(limiter, true, 80, 0);
        Settle(limiter, true, 80, 2);

        limiter.FullChargeRequested = true;
        Settle(limiter, true, 80, 4);
        Settle(limiter, true, 99, 6);
        Assert.Equal(0, fw.Mode);
        Assert.True(limiter.FullChargeRequested);

        Settle(limiter, true, 100, 8);
        Assert.False(limiter.FullChargeRequested);
        Assert.Equal(5, fw.Mode);
    }

    [Fact]
    public void Disabling_Restores_Normal_Charging_And_Drops_The_Full_Charge_Request()
    {
        var fw = new FakeFirmware();
        using var limiter = Create(fw);
        Settle(limiter, true, 90, 0);
        Settle(limiter, true, 90, 2);
        Assert.True(limiter.NeedsRestore);

        limiter.FullChargeRequested = true;
        Settle(limiter, false, 90, 4);
        Assert.Equal(BiosTransition.Restored, Settle(limiter, false, 90, 6));
        Assert.Equal(0, fw.Mode);
        Assert.False(limiter.NeedsRestore);
        Assert.False(limiter.FullChargeRequested);
    }

    [Fact]
    public void Exit_Restores_Normal_Charging()
    {
        var fw = new FakeFirmware();
        var limiter = Create(fw);
        Settle(limiter, true, 90, 0);
        limiter.Dispose();
        Assert.Equal(0, fw.Mode);
        Assert.False(limiter.NeedsRestore);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Launch_After_A_Crash_Restores_Normal_Charging(bool enabled)
    {
        var fw = new FakeFirmware { Mode = 5 };
        using var limiter = Create(fw, restoreFirst: true);
        Settle(limiter, enabled, 60, 0);
        Assert.Equal(0, fw.Mode);
    }

    [Fact]
    public void Limit_Lost_In_Sleep_Is_Applied_Again()
    {
        var fw = new FakeFirmware();
        using var limiter = Create(fw);
        Settle(limiter, true, 85, 0);
        Settle(limiter, true, 85, 2);
        fw.Mode = 0;
        Settle(limiter, true, 85, 80);
        Assert.Equal(5, fw.Mode);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Rejected_Or_Ignored_Command_Is_Never_Reported_As_Protected(bool reject, bool ignore)
    {
        var fw = new FakeFirmware { Reject = reject, IgnoreWrites = ignore };
        using var limiter = Create(fw);
        var seen = new List<BiosTransition>();
        for (int s = 0; s < 10; s += 2)
        {
            seen.Add(Settle(limiter, true, 90, s));
            Assert.False(limiter.IsActive);
        }
        Assert.Contains(BiosTransition.Faulted, seen);
        Assert.DoesNotContain(BiosTransition.Engaged, seen);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public void Accepts_Both_Known_Inhibit_Readbacks_Without_Writing(byte mode)
    {
        var fw = new FakeFirmware { Mode = mode };
        Assert.True(HpChargeLimiter.SendChargeCommand(true, fw.Invoke));
        Assert.Empty(fw.Writes);
    }
}
