using System.Xml.Linq;
using VictusHallGuard.Services.Telemetry;

namespace VictusHallGuard.Tests;

public sealed class BatteryReportTests
{
    private static BatteryReport? Parse(string battery, string history = "", string usage = "") =>
        BatteryReport.Parse(XDocument.Parse(
            $"""
             <BatteryReport xmlns="http://schemas.microsoft.com/battery/2012">
               <Batteries>{battery}</Batteries><RecentUsage>{usage}</RecentUsage><History>{history}</History>
             </BatteryReport>
             """));

    private static string Battery(int design, int full) =>
        $"<Battery><DesignCapacity>{design}</DesignCapacity><FullChargeCapacity>{full}</FullChargeCapacity></Battery>";

    private static string Usage(int hour, bool ac, int capacity, int discharge, string type = "Active") =>
        $"""<UsageEntry LocalTimestamp="2026-12-30T{hour:00}:00:00" Ac="{(ac ? 1 : 0)}" EntryType="{type}" ChargeCapacity="{capacity}" Discharge="{discharge}" FullChargeCapacity="50000" />""";

    private static string History(string start, int full, int active, int standby) =>
        $"""<HistoryEntry LocalStartDate="{start}T00:00:00" DesignCapacity="70000" FullChargeCapacity="{full}" ActiveDcEnergy="{active}" CsDcEnergy="{standby}" />""";

    [Fact]
    public void Reads_Health_Trend_And_Equivalent_Cycles()
    {
        var r = Parse(Battery(70000, 49000), History("2026-01-05", 56000, 130000, 10000) + History("2026-01-12", 52500, 70000, 0))!;
        Assert.Equal(70.0, r.HealthPercent, 3);
        Assert.Equal(3.0, r.EquivalentCycles!.Value, 3);
        Assert.Equal(new DateTime(2026, 1, 5), r.TrackedSince);
        Assert.Equal([80.0, 75.0], r.HealthHistory.Select(p => Math.Round(p.Percent, 3)));
    }

    [Fact]
    public void Counts_One_Charge_Per_Plug_In_And_Ignores_Top_Ups()
    {
        string usage =
            Usage(1, true, 10000, -20000) + Usage(2, true, 30000, -10000, "Suspend") + // one charge across two entries
            Usage(3, false, 40000, 15000) +
            Usage(4, true, 25000, -1000) +  // 2% top-up, not a charge
            Usage(5, false, 26000, 6000) +
            Usage(6, true, 20000, -5000) +  // exactly 10%
            Usage(7, true, 25000, 0, "ReportGenerated");
        var r = Parse(Battery(70000, 50000), usage: usage)!;
        Assert.Equal(2, r.RecentChargeCount);
        Assert.Equal(7, r.Levels.Count);
        Assert.Equal(20.0, r.Levels[0].Percent, 3);
        Assert.True(r.Levels[0].OnAc);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<Battery><DesignCapacity>0</DesignCapacity><FullChargeCapacity>50000</FullChargeCapacity></Battery>")]
    [InlineData("<Battery><DesignCapacity>x</DesignCapacity></Battery>")]
    public void Missing_Capacity_Is_Unavailable_Not_Zero_Health(string battery) => Assert.Null(Parse(battery));

    [Fact]
    public void Bad_Entries_Are_Skipped_And_Percentages_Stay_In_Range()
    {
        var r = Parse(Battery(70000, 72000),
            "<HistoryEntry />" + History("2026-01-05", 0, 0, 0),
            "<UsageEntry />" + Usage(1, false, 60000, 0))!;
        Assert.Equal(100.0, r.HealthPercent);
        Assert.Empty(r.HealthHistory);
        Assert.Null(r.EquivalentCycles);
        Assert.Equal(100.0, Assert.Single(r.Levels).Percent);
    }
}
