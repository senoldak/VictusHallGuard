using VictusHallGuard.Services.Guard;

namespace VictusHallGuard.Tests;

public sealed class PowerJournalTests
{
    private sealed class FakePowerRunner : IPowerCommandRunner
    {
        public List<string> Commands { get; } = new();

        public (int ExitCode, string StdOut) RunPowerCfg(string arguments)
        {
            Commands.Add(arguments);
            if (arguments == "/getactivescheme")
            {
                return (0, "Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)");
            }

            if (arguments.StartsWith("/q ", StringComparison.Ordinal))
            {
                return (0, """
                    Current AC Power Setting Index: 0x00000064
                    Current DC Power Setting Index: 0x0000005a
                    """);
            }

            return (0, string.Empty);
        }
    }

    [Fact]
    public void ApplyBoostCap_Writes_Journal_And_Crash_Recovery_Restores_Original_Values()
    {
        string tempJournal = Path.Combine(Path.GetTempPath(), $"vhg_journal_{Guid.NewGuid():N}.json");
        try
        {
            var runner1 = new FakePowerRunner();
            var service1 = new PowerMitigationService(runner1, tempJournal);

            Assert.True(service1.ApplyBoostCap(99));
            Assert.True(File.Exists(tempJournal));
            Assert.Contains(runner1.Commands, c => c.Contains("/setacvalueindex") && c.EndsWith(" 99"));

            // Simulate crash (do NOT call Dispose on service1) -> new instance recovers on startup.
            var runner2 = new FakePowerRunner();
            using var service2 = new PowerMitigationService(runner2, tempJournal);

            Assert.True(service2.RecoverUnfinishedJournalIfPresent());
            Assert.False(File.Exists(tempJournal));
            Assert.Contains(runner2.Commands, c => c.Contains("/setacvalueindex") && c.EndsWith(" 100"));
            Assert.Contains(runner2.Commands, c => c.Contains("/setdcvalueindex") && c.EndsWith(" 90"));
        }
        finally
        {
            if (File.Exists(tempJournal)) File.Delete(tempJournal);
        }
    }

    [Fact]
    public void ApplyBoostCap_With_DisablePerfBoost_Journals_And_Restores_Both_Settings()
    {
        string tempJournal = Path.Combine(Path.GetTempPath(), $"vhg_journal_boost_{Guid.NewGuid():N}.json");
        try
        {
            var runner1 = new FakePowerRunner();
            var service1 = new PowerMitigationService(runner1, tempJournal);

            Assert.True(service1.ApplyBoostCap(99, disablePerfBoost: true));
            Assert.Contains(runner1.Commands, c => c.Contains("be337238-0d82-4146-a960-4f3749d470c7 0"));

            var runner2 = new FakePowerRunner();
            using var service2 = new PowerMitigationService(runner2, tempJournal);
            Assert.True(service2.RecoverUnfinishedJournalIfPresent());
            Assert.Contains(runner2.Commands, c => c.Contains("be337238-0d82-4146-a960-4f3749d470c7 2"));
        }
        finally
        {
            if (File.Exists(tempJournal)) File.Delete(tempJournal);
        }
    }
}
