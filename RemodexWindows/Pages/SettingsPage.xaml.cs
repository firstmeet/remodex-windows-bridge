using Microsoft.UI.Xaml;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace RemodexWindows.Pages;

public sealed partial class SettingsPage : PageBase
{
    public SettingsPage()
    {
        InitializeComponent();
    }

    private async void ResetPairing_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null && await ConfirmResetPairingAsync())
        {
            await ViewModel.ResetPairingAsync();
        }
    }

    private async void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.SaveSettingsAsync();
        }
    }

    private async void TestRelay_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.TestRelayAsync();
        }
    }

    private async void PickRepoRoot_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null && await PickFolderAsync() is { } folder)
        {
            ViewModel.RepoRoot = folder;
        }
    }

    private async void PickStateDirectory_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null && await PickFolderAsync() is { } folder)
        {
            ViewModel.StateDirectory = folder;
        }
    }

    private async void PickSessionsDirectory_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null && await PickFolderAsync() is { } folder)
        {
            ViewModel.SessionsDirectory = folder;
        }
    }

    private void OpenStateDirectory_Click(object sender, RoutedEventArgs e)
    {
        ViewModel?.OpenStateDirectory();
    }

    private void OpenSessionsDirectory_Click(object sender, RoutedEventArgs e)
    {
        ViewModel?.OpenSessionsDirectory();
    }

    private static async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.CurrentWindow));
        picker.FileTypeFilter.Add("*");
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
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
