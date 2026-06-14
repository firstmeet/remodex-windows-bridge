using Microsoft.UI.Xaml;

namespace RemodexWindows.Pages;

public sealed partial class ThreadsPage : PageBase
{
    public ThreadsPage()
    {
        InitializeComponent();
    }

    private async void ResumeLast_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.ResumeLastThreadAsync();
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.RefreshAsync();
        }
    }

    private async void ResumeSelected_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.ResumeSelectedThreadAsync();
        }
    }
}
