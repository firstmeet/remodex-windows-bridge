using Microsoft.UI.Xaml;

namespace RemodexWindows.Pages;

public sealed partial class ConnectionPage : PageBase
{
    public ConnectionPage()
    {
        InitializeComponent();
    }

    private async void StartBridge_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.StartBridgeAsync();
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.RefreshAsync();
        }
    }

    private async void StopBridge_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.StopBridgeAsync();
        }
    }

    private async void RestartBridge_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.RestartBridgeAsync();
        }
    }
}
