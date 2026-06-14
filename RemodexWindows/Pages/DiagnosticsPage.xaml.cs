using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;

namespace RemodexWindows.Pages;

public sealed partial class DiagnosticsPage : PageBase
{
    public DiagnosticsPage()
    {
        InitializeComponent();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.RunDiagnosticsAsync();
        }
    }

    private void OpenDiagnostic_Click(object sender, RoutedEventArgs e)
    {
        ViewModel?.OpenDiagnostic(ViewModel.SelectedDiagnostic);
    }

    private void CopyDiagnostic_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedDiagnosticDetail is not { Length: > 0 } detail)
        {
            return;
        }

        var package = new DataPackage();
        package.SetText(detail);
        Clipboard.SetContent(package);
    }

    private void CopyDiagnosticBundle_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null)
        {
            return;
        }

        var package = new DataPackage();
        package.SetText(ViewModel.BuildDiagnosticBundle());
        Clipboard.SetContent(package);
    }
}
