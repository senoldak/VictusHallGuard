using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using VictusHallGuard.Models;
using VictusHallGuard.Services.Guard;

namespace VictusHallGuard;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private MainWindow? _mainWindow;
    private readonly UiErrorPolicy _uiErrors = new(DateTimeOffset.UtcNow);
    private string? _restartArguments;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            if (_mainWindow is null)
            {
                // Startup failed: there is no guard to keep alive, so let the process end.
                WriteCrashLog("DispatcherUnhandledException", args.Exception);
                return;
            }

            args.Handled = true;
            HandleUiError(args.Exception);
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

    /// <summary>Keeps thermal protection running through UI errors such as a missing font file.</summary>
    public void HandleUiError(Exception ex)
    {
        var action = _uiErrors.Record(DateTimeOffset.UtcNow, out bool shouldLog);
        if (shouldLog)
        {
            WriteCrashLog("UiError", ex);
        }

        if (action == UiErrorAction.Restart && _restartArguments is null)
        {
            _restartArguments = _mainWindow is { IsVisible: true } ? "" : "--minimized";
            Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    _mainWindow?.ShutdownCleanly();
                }
                finally
                {
                    Shutdown(); // Always finish, or the app would stay open with its guard stopped.
                }
            });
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
        if (_restartArguments is not null && Environment.ProcessPath is { } path)
        {
            // Started only after the mutex is released, or the new instance would refuse to run.
            Process.Start(path, _restartArguments);
        }
        base.OnExit(e);
    }
}
