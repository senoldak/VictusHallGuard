using System.IO;
using System.Text.Json;
using VictusHallGuard.Models;

namespace VictusHallGuard.Services.Guard;

public sealed class JsonlEventLogger
{
    private readonly string _logDir;
    private readonly object _sync = new();

    public string LogDirectory => _logDir;

    public JsonlEventLogger(string? logDirectory = null)
    {
        _logDir = logDirectory ?? Path.Combine(AppConfig.ConfigDirectory, "logs");
        Directory.CreateDirectory(_logDir);
    }

    public void Log(GuardEventRecord record)
    {
        try
        {
            var filePath = Path.Combine(_logDir, $"guard-{record.Timestamp:yyyy-MM-dd}.jsonl");
            var line = JsonSerializer.Serialize(record) + Environment.NewLine;
            lock (_sync)
            {
                File.AppendAllText(filePath, line);
            }
        }
        catch
        {
            // Never crash protection loop due to logging I/O error.
        }
    }
}
