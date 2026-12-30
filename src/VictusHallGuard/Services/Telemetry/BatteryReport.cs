using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Xml.Linq;

namespace VictusHallGuard.Services.Telemetry;

public sealed record BatteryHealthPoint(DateTime Date, double Percent);

public sealed record BatteryLevelPoint(DateTime Time, double Percent, bool OnAc);

/// <summary>
/// Battery health and usage from the Windows battery report (powercfg /batteryreport).
/// Windows already keeps this history, so the app stores nothing itself. The firmware cycle
/// counter reads 0 on 8BD4, so cycles are derived from the energy drawn from the battery.
/// </summary>
public sealed record BatteryReport(
    double DesignWh,
    double FullChargeWh,
    double HealthPercent,
    double? EquivalentCycles,
    DateTime? TrackedSince,
    int RecentChargeCount,
    IReadOnlyList<BatteryHealthPoint> HealthHistory,
    IReadOnlyList<BatteryLevelPoint> Levels)
{
    public const int RecentDays = 14; // The longest usage period powercfg supports.
    private const double MinChargePercent = 10.0; // Smaller gains are top-ups, not charges.
    private const int TimeoutMs = 20_000;

    /// <summary>Takes about a second, so never call this on the UI thread. Returns null when unavailable.</summary>
    public static BatteryReport? Read()
    {
        string path = Path.Combine(Path.GetTempPath(), $"VictusHallGuard-{Guid.NewGuid():N}.xml");
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "powercfg.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (string arg in (string[])["/batteryreport", "/xml", "/duration", RecentDays.ToString(CultureInfo.InvariantCulture), "/output", path])
            {
                start.ArgumentList.Add(arg);
            }

            using var process = Process.Start(start);
            if (process is null)
            {
                return null;
            }

            if (!process.WaitForExit(TimeoutMs))
            {
                process.Kill();
                return null;
            }

            return process.ExitCode == 0 ? Parse(XDocument.Load(path)) : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { File.Delete(path); } catch { /* A leftover temp file is harmless. */ }
        }
    }

    public static BatteryReport? Parse(XDocument document)
    {
        XElement? root = document.Root;
        XNamespace ns = root?.Name.Namespace ?? XNamespace.None;
        var battery = root?.Element(ns + "Batteries")?.Element(ns + "Battery");
        double? design = Number(battery?.Element(ns + "DesignCapacity")?.Value);
        double? full = Number(battery?.Element(ns + "FullChargeCapacity")?.Value);
        if (design is not > 0 || full is not > 0)
        {
            return null;
        }

        var health = new List<BatteryHealthPoint>();
        double drawnMwh = 0;
        foreach (var entry in root!.Elements(ns + "History").Elements(ns + "HistoryEntry"))
        {
            if (Time(entry, "LocalStartDate") is { } date && Number(entry, "FullChargeCapacity") is > 0 and var capacity)
            {
                health.Add(new(date, Percent(capacity, design.Value)));
                drawnMwh += (Number(entry, "ActiveDcEnergy") ?? 0) + (Number(entry, "CsDcEnergy") ?? 0);
            }
        }

        var levels = new List<BatteryLevelPoint>();
        int charges = 0;
        double gained = 0; // Percent gained since the charger was connected.
        foreach (var entry in root.Elements(ns + "RecentUsage").Elements(ns + "UsageEntry"))
        {
            if (Time(entry, "LocalTimestamp") is not { } time ||
                Number(entry, "ChargeCapacity") is not { } capacity ||
                Number(entry, "FullChargeCapacity") is not { } entryFull || entryFull <= 0)
            {
                continue;
            }

            bool onAc = entry.Attribute("Ac")?.Value == "1";
            levels.Add(new(time, Percent(capacity, entryFull), onAc));

            double before = gained;
            gained = onAc ? gained + Math.Max(0, -(Number(entry, "Discharge") ?? 0)) * 100.0 / entryFull : 0;
            if (before < MinChargePercent && gained >= MinChargePercent)
            {
                charges++;
            }
        }

        return new BatteryReport(
            design.Value / 1000.0, full.Value / 1000.0, Percent(full.Value, design.Value),
            drawnMwh > 0 ? drawnMwh / design.Value : null,
            health.Count > 0 ? health[0].Date : null,
            charges, health, levels);
    }

    private static double Percent(double part, double whole) => Math.Clamp(part * 100.0 / whole, 0, 100);

    private static double? Number(XElement entry, string attribute) => Number(entry.Attribute(attribute)?.Value);

    private static double? Number(string? text) =>
        double.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out double value) ? value : null;

    private static DateTime? Time(XElement entry, string attribute) =>
        DateTime.TryParse(entry.Attribute(attribute)?.Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ? value : null;
}
