using System.Windows;
using System.Windows.Threading;
using Vergil.Desktop.Services;
using Vergil.Infrastructure.Settings;

namespace Vergil.Desktop;

public partial class App : System.Windows.Application
{
    private SingleInstanceGuard? _singleInstance;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        base.OnStartup(e);

        DesktopStartupCoordinator.ExecuteStartup(
            args: e.Args,
            inspector: new WindowsProcessTokenInspector(),
            acquireSingleInstance: () =>
            {
                _singleInstance = new SingleInstanceGuard();
                if (!_singleInstance.TryAcquirePrimaryInstance())
                {
                    _singleInstance.Dispose();
                    _singleInstance = null;
                    return false;
                }
                return true;
            },
            initializeAndShowMainWindow: launchedMinimizedArg =>
            {
                _mainWindow = new MainWindow(launchedMinimizedArg);
                MainWindow = _mainWindow;

                if (_singleInstance is not null)
                {
                    _singleInstance.ActivationRequested += (_, _) =>
                    {
                        Dispatcher.InvokeAsync(() => _mainWindow?.RestoreAndActivate());
                    };
                }

                if (_mainWindow.ShouldStartMinimizedToTray)
                {
                    _mainWindow.StartMinimizedInBackground();
                }
                else
                {
                    _mainWindow.Show();
                }
            },
            showErrorDialog: (title, message) =>
            {
                System.Windows.MessageBox.Show(
                    message,
                    title,
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            },
            shutdownApplication: exitCode => Shutdown(exitCode));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        _singleInstance = null;
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        System.Windows.MessageBox.Show(
            $"An unexpected application error occurred:\n\n{e.Exception.Message}",
            "VERGIL — Unexpected Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);

        e.Handled = true;
    }
}
