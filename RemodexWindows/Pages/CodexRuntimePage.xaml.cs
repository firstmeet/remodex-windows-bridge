using Microsoft.UI.Xaml;

namespace RemodexWindows.Pages;

public sealed partial class CodexRuntimePage : PageBase
{
    public CodexRuntimePage()
    {
        InitializeComponent();
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.StartBridgeAsync();
        }
    }

    private async void Resume_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.ResumeLastThreadAsync();
        }
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.StopBridgeAsync();
        }
    }

    private async void Restart_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.RestartBridgeAsync();
        }
    }
}
