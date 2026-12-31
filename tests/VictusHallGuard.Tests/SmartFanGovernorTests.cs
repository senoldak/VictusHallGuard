using VictusHallGuard.Services.Guard;

namespace VictusHallGuard.Tests;

public sealed class SmartFanGovernorTests
{
    private static readonly DateTimeOffset T = new(2026, 12, 23, 1, 0, 0, TimeSpan.Zero);

    /// <summary>Degrees per watt above 35°C, roughly fitted to the 8BD4 measurements.</summary>
    private static double Resistance(int level) =>
        level < 20 ? 4.0 : level < 30 ? 2.8 - (level - 20) * 0.07 : level < 40 ? 2.1 - (level - 30) * 0.08 : 1.3 - (level - 40) * 0.02;

    private static List<(double Temp, int Level)> Simulate(double watts, int minutes, double startTemp = 45)
    {
        var fan = new SmartFanGovernor();
        var noise = new Random(1);
        var history = new List<(double, int)>();
        double temp = startTemp;
        for (int s = 0; s < minutes * 60; s += 2)
        {
            int level = fan.Update(temp + noise.NextDouble() * 3 - 1.5, watts, T.AddSeconds(s));
            temp += (35 + watts * Resistance(level) - temp) * (1 - Math.Exp(-2 / 60.0));
            history.Add((temp, level));
        }

        return history;
    }

    [Theory]
    [InlineData(6)]
    [InlineData(10)]
    [InlineData(14)]
    [InlineData(18)]
    [InlineData(22)]
    [InlineData(27)]
    [InlineData(33)]
    public void Settles_Below_The_Raise_Limit_Without_Hunting(double watts)
    {
        var settled = Simulate(watts, 30).Skip(15 * 30).ToList();
        int changes = settled.Zip(settled.Skip(1)).Count(p => p.First.Level != p.Second.Level);

        Assert.All(settled, p => Assert.True(p.Temp < SmartFanGovernor.RaiseAboveC + 2, $"{p.Temp:F1}C at level {p.Level}"));
        Assert.True(changes <= 2, $"{changes} level changes in 15 minutes: {string.Join(' ', settled.Select(p => p.Level).Distinct())}");
    }

    [Fact]
    public void Light_Load_Uses_A_Low_Level()
    {
        Assert.InRange(Simulate(14, 30)[^1].Level, SmartFanGovernor.MinLevel, 30);
    }

    [Fact]
    public void One_Hot_Sample_Does_Not_Start_The_Fans()
    {
        var fan = new SmartFanGovernor();
        for (int s = 0; s <= 60; s += 2)
        {
            Assert.Equal(0, fan.Update(s == 30 ? 85 : 55, 12, T.AddSeconds(s)));
        }
    }

    [Fact]
    public void Power_Jump_Adds_One_Step_Before_The_Temperature_Follows()
    {
        var fan = new SmartFanGovernor();
        for (int s = 0; s < 60; s += 2) fan.Update(68, 12, T.AddSeconds(s));
        Assert.Equal(SmartFanGovernor.MinLevel, fan.Level);

        for (int s = 60; s < 120; s += 2) fan.Update(68, 32, T.AddSeconds(s));
        Assert.Equal(SmartFanGovernor.MinLevel + SmartFanGovernor.PowerJumpStep, fan.Level);
    }

    [Fact]
    public void Releases_The_Fans_Only_After_Staying_Cool()
    {
        var fan = new SmartFanGovernor();
        fan.Update(70, 12, T);
        int s = 2;
        for (; s < 60; s += 2) Assert.NotEqual(0, fan.Update(50, 8, T.AddSeconds(s)));
        for (; s < 120; s += 2) fan.Update(50, 8, T.AddSeconds(s));
        Assert.Equal(0, fan.Level);
    }

    [Fact]
    public void Level_Stays_Valid_And_Steps_Are_Paced_For_Any_Input()
    {
        var random = new Random(7);
        for (int run = 0; run < 200; run++)
        {
            var fan = new SmartFanGovernor();
            var now = T;
            var lastChange = DateTimeOffset.MinValue;
            int previous = 0;
            for (int i = 0; i < 500; i++)
            {
                now = now.AddSeconds(random.Next(20) == 0 ? random.Next(0, 5000) : random.NextDouble() * 4);
                double? power = random.Next(10) == 0 ? null : random.NextDouble() * 80;
                int level = fan.Update(20 + random.NextDouble() * 85, power, now);

                Assert.True(level == 0 || (level is >= SmartFanGovernor.MinLevel and <= SmartFanGovernor.MaxLevel && level % SmartFanGovernor.LevelStep == 0));
                if (level != previous)
                {
                    if (previous != 0) Assert.True((now - lastChange).TotalSeconds >= 10);
                    lastChange = now;
                }

                previous = level;
            }
        }
    }
}
