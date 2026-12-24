using VictusHallGuard.Services.Guard;

namespace VictusHallGuard.Tests;

public sealed class UiErrorPolicyTests
{
    private static readonly DateTimeOffset T = new(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Isolated_Errors_Never_Restart()
    {
        var policy = new UiErrorPolicy(T);
        for (int m = 0; m < 600; m += 2)
        {
            Assert.Equal(UiErrorAction.Continue, policy.Record(T.AddMinutes(m), out bool log));
            Assert.True(log);
        }
    }

    [Fact]
    public void Burst_Restarts_After_Minimum_Uptime()
    {
        var policy = new UiErrorPolicy(T);
        for (int i = 0; i < UiErrorPolicy.BurstCount - 1; i++)
        {
            Assert.Equal(UiErrorAction.Continue, policy.Record(T.AddMinutes(20).AddSeconds(i * 2), out _));
        }
        Assert.Equal(UiErrorAction.Restart, policy.Record(T.AddMinutes(20).AddSeconds(8), out _));
    }

    [Fact]
    public void Persistent_Errors_Right_After_Launch_Keep_Running_With_Bounded_Logging()
    {
        var policy = new UiErrorPolicy(T);
        int logged = 0;
        for (int s = 0; s < 600; s += 2)
        {
            Assert.Equal(UiErrorAction.Continue, policy.Record(T.AddSeconds(s), out bool log));
            if (log) logged++;
        }
        Assert.InRange(logged, UiErrorPolicy.BurstCount, UiErrorPolicy.BurstCount * 11);
        Assert.Equal(UiErrorAction.Restart, policy.Record(T.AddSeconds(600), out _));
    }
}
