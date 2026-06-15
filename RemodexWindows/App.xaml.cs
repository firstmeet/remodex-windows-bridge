using Microsoft.UI.Xaml;
using RemodexWindows.Services;
using RemodexWindows.ViewModels;

namespace RemodexWindows;

public partial class App : Application
{
    private Window? _window;
    private TrayLifecycleService? _trayLifecycle;

    public static Window CurrentWindow => ((App)Current)._window
        ?? throw new InvalidOperationException("The Remodex window has not been created yet.");

    public App()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception exception)
            {
                StartupDiagnostics.WriteException("AppDomain.UnhandledException", exception);
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            StartupDiagnostics.WriteException("TaskScheduler.UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        InitializeComponent();
        UnhandledException += (_, args) =>
        {
            StartupDiagnostics.WriteException("Application.UnhandledException", args.Exception);
            args.Handled = true;
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        StartupDiagnostics.Write("OnLaunched");
        var bridgeService = new NativeBridgeControlService();
        var shellViewModel = new ShellViewModel(bridgeService);
        var mainWindow = new MainWindow(shellViewModel);
        _window = mainWindow;
        _trayLifecycle = new TrayLifecycleService(mainWindow, shellViewModel);
        mainWindow.AttachTrayLifecycle(_trayLifecycle);
        mainWindow.Activate();
        StartupDiagnostics.Write("MainWindow activated");
    }
}
