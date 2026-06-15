using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using RemodexWindows.Pages;
using RemodexWindows.Services;
using RemodexWindows.ViewModels;

namespace RemodexWindows;

public sealed partial class MainWindow : Window
{
    private TrayLifecycleService? _trayLifecycle;
    private readonly DispatcherTimer _autoRefreshTimer = new();

    public ShellViewModel ViewModel { get; }

    public MainWindow(ShellViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.Title = "Remodex";
        AppWindow.TitleBar.PreferredTheme = Microsoft.UI.Windowing.TitleBarTheme.UseDefaultAppMode;
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        ApplyTheme(ViewModel.Settings.Theme);
        ViewModel.ThemeChanged = ApplyTheme;
        ViewModel.RefreshSettingsChanged = ApplyRefreshSettings;
        _autoRefreshTimer.Tick += AutoRefreshTimer_Tick;
        ApplyRefreshSettings(ViewModel.Settings);

        ShellNavigation.SelectedItem = DashboardItem;
        NavigateTo("dashboard");
        _ = RunUiTaskAsync(() => ViewModel.InitializeAsync(), "Initialize");

        AppWindow.Closing += AppWindow_Closing;
    }

    public void AttachTrayLifecycle(TrayLifecycleService trayLifecycle)
    {
        _trayLifecycle = trayLifecycle;
    }

    private void AppWindow_Closing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (_trayLifecycle is not null && !_trayLifecycle.IsExiting)
        {
            args.Cancel = true;
            _trayLifecycle.HideWindow();
        }
    }

    private void ShellNavigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
        {
            NavigateTo(tag);
        }
    }

    private void NavigateTo(string tag)
    {
        var pageType = tag switch
        {
            "pairing" => typeof(PairingPage),
            "connection" => typeof(ConnectionPage),
            "runtime" => typeof(CodexRuntimePage),
            "threads" => typeof(ThreadsPage),
            "diagnostics" => typeof(DiagnosticsPage),
            "settings" => typeof(SettingsPage),
            _ => typeof(DashboardPage),
        };

        if (ContentFrame.CurrentSourcePageType != pageType)
        {
            ContentFrame.Navigate(pageType, ViewModel);
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await RunUiTaskAsync(() => ViewModel.RefreshAsync(), "Refresh");
    }

    private async void StartBridge_Click(object sender, RoutedEventArgs e)
    {
        await RunUiTaskAsync(() => ViewModel.StartBridgeAsync(), "Start bridge");
    }

    private void ApplyTheme(string theme)
    {
        var elementTheme = theme switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };

        RootGrid.RequestedTheme = elementTheme;
        ShellNavigation.RequestedTheme = elementTheme;
        ContentFrame.RequestedTheme = elementTheme;
        TitleBar.RequestedTheme = elementTheme;
        AppWindow.TitleBar.PreferredTheme = elementTheme switch
        {
            ElementTheme.Light => Microsoft.UI.Windowing.TitleBarTheme.Light,
            ElementTheme.Dark => Microsoft.UI.Windowing.TitleBarTheme.Dark,
            _ => Microsoft.UI.Windowing.TitleBarTheme.UseDefaultAppMode,
        };
    }

    private void ApplyRefreshSettings(Models.AppSettings settings)
    {
        _autoRefreshTimer.Stop();
        if (!settings.AutoRefreshEnabled)
        {
            return;
        }

        _autoRefreshTimer.Interval = TimeSpan.FromSeconds(settings.AutoRefreshIntervalSeconds);
        _autoRefreshTimer.Start();
    }

    private async void AutoRefreshTimer_Tick(object? sender, object e)
    {
        if (ViewModel.CanRunCommand)
        {
            await RunUiTaskAsync(() => ViewModel.RefreshAsync(), "Auto refresh");
        }
    }

    private async Task RunUiTaskAsync(Func<Task> action, string source)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            Services.StartupDiagnostics.WriteException($"MainWindow.{source}", ex);
            ViewModel.ReportCommandError(ex);
        }
    }
}
