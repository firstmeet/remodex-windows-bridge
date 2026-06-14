using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;

namespace RemodexWindows.Pages;

public sealed partial class PairingPage : PageBase
{
    public PairingPage()
    {
        InitializeComponent();
    }

    private async void RefreshPairing_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.RefreshPairingAsync();
        }
    }

    private async void ResetPairing_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null && await ConfirmResetPairingAsync())
        {
            await ViewModel.ResetPairingAsync();
        }
    }

    private void CopyPairingPayload_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.Pairing.QrPayload is not { Length: > 0 } payload)
        {
            return;
        }

        var package = new DataPackage();
        package.SetText(payload);
        Clipboard.SetContent(package);
    }

    private async Task<bool> ConfirmResetPairingAsync()
    {
        var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
        {
            Title = "Reset pairing?",
            Content = "This clears the saved local trust state and the iPhone will need to scan a fresh QR code.",
            PrimaryButtonText = "Reset",
            CloseButtonText = "Cancel",
            DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };

        return await dialog.ShowAsync() == Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary;
    }
}
