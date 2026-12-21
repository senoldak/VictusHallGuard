using System.IO;
using System.Threading;
using System.Windows;
using VictusHallGuard.Models;

namespace VictusHallGuard;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            WriteCrashLog("DispatcherUnhandledException", args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                WriteCrashLog("UnhandledException", ex);
            }
        };

        _singleInstanceMutex = new Mutex(initiallyOwned: true, "Global\\VictusHallGuard_SingleInstance", out bool createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                "VictusHallGuard zaten arka planda çalışıyor (sistem tepsisini kontrol edin).",
                "VictusHallGuard",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        try
        {
            bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
            _mainWindow = new MainWindow(startMinimized);
            if (!startMinimized)
            {
                _mainWindow.Show();
            }
        }
        catch (Exception ex)
        {
            WriteCrashLog("StartupException", ex);
            throw;
        }
    }

    private static void WriteCrashLog(string source, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(AppConfig.ConfigDirectory);
            File.AppendAllText(
                Path.Combine(AppConfig.ConfigDirectory, "crash.log"),
                $"[{DateTimeOffset.Now:O}] {source}: {ex}{Environment.NewLine}");
        }
        catch
        {
            // Ignore logging failures during crash handling.
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _mainWindow?.ShutdownCleanly();
        if (_ownsMutex)
        {
            try
            {
                _singleInstanceMutex?.ReleaseMutex();
            }
            catch
            {
                // Ignore if already released.
            }
        }
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
